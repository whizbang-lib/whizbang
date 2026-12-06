# Addressed delivery: publishers address events, subscriptions keep two fixed rules (#2835 stage 2): design note

Status: DECIDED (owner, 2026-12-05). Direction approved on 2026-12-05, and every recommendation in section 10 accepted
the same day: D1 (b) the mode is named Addressed, D2 (c), D3 (a) with (b) available, D4 (a), D5 (a), D6 (a), D7 (a),
D8 phases 1 to 3 in 1.0, D9 one new issue. No code yet.
Builds on: #2835 (stage 1, the filtering-mode setting with `ReceiveEverything` and `Exclude`, on
`fix/servicebus-long-exclusions-2835`), #2826 (provisioning cache, single-flight recovery), #2058 (consumer registry),
#2060 (fleet keep-set advertisement with a dwell, decided but not built), #2615 (negotiation for mixed releases),
#1720 and #2091 (receive-boundary discards), #2089 (command inbox allow-list).
Related, not required: #2079 (clean-sheet one-mailbox design), #1474 (optional central service).
Evidence: develop @ 28a2fb0dc, file references below; Azure Service Bus throttling page (updated 2026-10-31).

## 0. Summary

Today a service receives every event on each topic it subscribes to and drops the ones it does not consume at the
receive boundary. The `Exclude` mode asks the broker to drop them instead, with one SQL `NOT IN` rule, which stops
working past 1,024 characters (about 12 subjects) and has to be rewritten whenever the consumed set changes.

**Addressed** inverts the question. The publisher already knows the message type; if it also knows which services
consume that type, it can address the message. Each event carries one application property per recipient service
(`whizbang.to.<service>`) or a `whizbang.broadcast` flag. Each subscription has the same two correlation rules forever:
"addressed to me" and "broadcast". Correlation rules have no length limit, add no per-send credit charge, and never
change on a deploy.

The publisher learns recipients from a **consumer directory**: every service advertises what it keeps at the receive
boundary (consumed, absorbed, runtime-subscribed), and every service stores what the others advertised in its own
database. When a publisher's view cannot be trusted, it sets `broadcast`. When a consumer starts consuming a new type, it
holds a temporary bridge rule until every live publisher has acknowledged its new advertisement. Integrity's checkpoint
and backfill heal anything left.

The invariant every choice below serves: **a failure in Addressed delivery over-delivers; it never drops a message a
service keeps.** The one place where that needed a cost decision is a publisher on a release that does not stamp
(section 3.4, decided as D2 (c): a safety rule by default).

## 1. What the code does today (the facts the design rests on)

| Fact | Where |
|---|---|
| An event is published to the topic named by its contract namespace, lowercase; its subject (`sys.Label`) is the type subject from `EventSubject.For`. | `NamespaceOutboxStrategy`, `DomainTopicOutboxStrategy`, `Routing/EventSubject` |
| Each service has one subscription per event topic, named from `SubscriberName` (the service name). | `TransportSubscriptionBuilder.BuildEventDestinations`, `AzureServiceBusTransport._deriveSubscriptionName` |
| Destination and per-item metadata become Service Bus application properties (and RabbitMQ headers) on both the single and the batch publish path. | `AzureServiceBusTransport.cs` lines 826-895 and `_createServiceBusMessage` 1073-1143; `RabbitMQTransport.cs` 309-329, 483-511 |
| Not every publish goes through `TransportPublishStrategy`: integrity workers, the operating-mode control transport, `DispatcherTransportBridge`, `TransportManager` and the signal bus call `ITransport.PublishAsync` directly. Decorators (`NamespaceRoutingTransport`, `OperatingModeTransportGuard`) wrap the transport itself. | grep of `.PublishAsync(` callers |
| `Exclude` is one SQL rule `sys.Label IS NULL OR NOT (sys.Label IN (...))`. Over 1,024 characters it logs `LogExclusionTooLong` and returns, keeping `$Default`. It cannot be split, because the broker delivers when any rule matches. | `ServiceBusEntityProvisioning.ApplyExcludedEventTypesAsync` |
| Rule convergence already follows add-before-remove for exclusions, and the routing-pattern path documents why a delete-then-create opens a no-rule window. | same file, `_alreadyConverged`, `_removeMatchAllDefaultAsync` |
| The command inbox is already an allow-list: exact subjects as `LIKE` clauses split across SQL rules. | `NamespaceInboxStrategy` (#2089), `SplitIntoRules` |
| On RabbitMQ, event queues bind `#` on a per-namespace **topic** exchange. No RabbitMQ code reads `ExcludedEventSubjects`, so exclusions are not applied at that broker today; the receive gate drops the excess. | `RabbitMQEntityProvisioning.DeclareSubscriptionInfrastructureAsync`; grep for `ExcludedEventSubjects` |
| The receive gate keeps a message when the consumer registry, the runtime receptor registry, the composite check or the discard policy (absorbed namespaces, tags) keeps it. Everything else is stored settled (#1720) or, for framework traffic, discarded with no row (#2091). | `ReceiveConsumerGate.Keeps`, `MessageDiscardPolicy` |
| `IConsumerRegistry` enumerates compile-time consumers only. Runtime-registered receptors are answered by the predicate but not listed. | `IConsumerRegistry` remarks |
| Runtime event subscriptions (`AddRuntimeEventSubscription<T>`) are known at startup and already feed topic discovery and the exclusion planner. | `RuntimeEventSubscription.cs`, `ExcludedEventTypePlanner.Plan` |
| An absorbed namespace is matched exactly against the payload namespace, which is the topic. | `MessageDiscardPolicy._isAbsorbedNamespace` |
| Within one service, instances learn each other through `wh_service_instances` in the service's own database; capability levels for mixed releases ride the heartbeat metadata (stored-form level, partition-ownership level, shared-vector state). | `HeartbeatRequest` metadata keys |
| Across services, the only periodic broadcast is `IntegrityCheckpoint` (once per window per service, by compare-and-swap claim, default 60 s), carrying `OriginServiceName`, `OwnedDomains`, `RequestTopic` and `RuleFingerprint`. It rides the system broadcast or control topic. | `IntegrityCheckpoint.cs`, `IntegrityCheckpointWorker` |
| The fleet keep-set advertisement the brief refers to is **decided in #2060 but not built**. Addressed builds it; integrity cleanup then reuses it. | #2060 (open); grep finds no advertisement code |
| Subscription growth backfill exists: a type newly consumed on a later boot is backfilled from its owner, paced, **state-only** (perspectives rebuild; triggers and business receptors do not re-fire). | `SubscriptionExpansionWorker`, `SubscriptionBackfillWorker` |
| Directed integrity traffic (repair, redelivery, bundles) travels on each service's own control inbox, not on event topics. Addressed delivery does not touch it. | `RepairTopicResolver` |

Service Bus Standard pricing facts used below (throttling page): 1,000 credits per second per namespace; data operations
1 credit per 8 KB, rounded up, for both send and receive; complete, abandon or defer 1 credit; management operations 10
credits; **each send to a topic pays an extra ceil(non-correlation rules across all of the topic's subscriptions / 20)**,
where SQL rules and the match-all `$Default` count and correlation rules do not; fan-out itself is free.

## 2. The consumer directory

### 2.1 What a service advertises

One **directory entry** per service:

```text
ConsumerDirectoryAdvertisement           (framework control message, whizbang.core namespace)
  ServiceName          string            normalized exactly as the subscription rule names it (section 2.5)
  Generation           long              bumped whenever the advertised set changes; a counter, never a timestamp
  ProtocolLevel        int               min over this service's live instances (0 = cannot stamp, 1 = stamps)
  AddressedTopics       string[]          topics on which this service's subscription is in Addressed mode
  Types                string[]          normalized wire type names this service keeps
  Namespaces           string[]          absorbed namespaces (namespace consumers)
  Applied              {service: long}   for every entry it holds, the generation it has applied (the acknowledgment)
  Complete             bool              false when the set was truncated to fit (section 2.6)
```

**The advertised set is the receive gate, enumerated.** It is exactly the set of types for which
`ReceiveConsumerGate.Keeps` answers true, plus the absorbed namespaces: compile-time consumers (receptors, perspectives,
lifecycle receptors, tag consumers per stage 1, the composite fan-out, the collective sink), runtime event subscriptions,
and runtime-registered receptors. Two things are new:

- The runtime receptor registry gains an enumeration and a change notification (the types it holds, raised on
  `Register` and `Unregister`). Generic registration already names the type, so no reflection is needed.
- One function, `KeepSet.Enumerate`, produces the set. The receive gate and the advertiser cannot disagree because a test
  checks every catalog type both ways (C1 in section 9).

### 2.2 From instances to one service entry

Each instance computes its own keep set at startup and on every runtime registration change. It stores the set once,
deduplicated by fingerprint, in a small table (`wh_keep_sets(fingerprint, types, namespaces)`): every instance of one
release shares one row. Its heartbeat metadata carries only the fingerprint and its protocol level, so the hot heartbeat
UPSERT grows by about 40 bytes and never by the set itself.

Once per advertisement window, one instance of the service wins the window by compare-and-swap (the same claim shape as
`AdvanceIntegrityCheckpointAsync`) and builds the entry:

- **Union** of the keep sets of all live instances, so a rolling deploy never shrinks the entry while old and new
  instances overlap.
- **Shrink only after a dwell.** Each type carries a "last kept at" time (database clock). A type no live instance keeps
  leaves the entry only after `ShrinkDwell` (default 15 minutes), which covers a rolling deploy followed by a rollback.
  Growth is immediate.
- `ProtocolLevel` is the minimum over live instances, the #2615 pattern: one old instance makes the whole service level 0.
- `Generation` increases whenever `Types`, `Namespaces` or `AddressedTopics` change.

### 2.3 Where it lives and how it travels

Decided (D4, 2026-12-05): **advertised on the framework control topic, stored in every service's own database.**

- Publish: on change (debounced, a few seconds) and otherwise once per window (`AdvertiseInterval`, default 60 s, the
  checkpoint cadence). It is control-class traffic: a time to live of a few intervals, no dead-lettering, safe to lose,
  because the next window resends the whole state.
- Receive: each service's control subscription delivers it to one instance, which upserts
  `wh_consumer_directory(service_name, generation, protocol_level, types, namespaces, addressed_topics, applied,
  last_heard_at)` when the generation is newer, then signals its peers over the signal bus so every instance reloads its
  in-memory index. Stale or duplicate generations are ignored, so ordering and redelivery do not matter.
- Publish-time lookup is an in-memory map from type name to recipient service names (plus namespace to recipients). No
  database read on the publish path.

Why not the alternatives: a shared table assumes services share a database, which they do not; a central service is the
optional #1474 path and cannot be the baseline; riding `IntegrityCheckpoint` would tie delivery to integrity's settings
and enlarge a message that consumers already parse on a hot integrity path.

**Propagation latency.** Change-driven publish plus one broker hop plus a signal-bus fan-out: a few seconds in the normal
case; one `AdvertiseInterval` when the change-driven message is lost. The handshake (section 3) makes latency a cost
(bridge time), never a loss.

### 2.4 Mixed releases (wire versioning)

- The advertisement is additive JSON with a `[PinnedId]`. A newer field read by an older release is ignored; an older
  shape read by a newer release reads missing fields as their safe value (`ProtocolLevel` 0, `Complete` false,
  `Applied` empty).
- A service on a release without the feature never advertises. A receiver that does not know the type discards it on
  receipt (framework traffic, #2091), so old releases pay one receive and nothing more.
- A publisher on a release that does not stamp is the hard case. It is handled at the subscription, not the directory:
  section 3.4.

### 2.5 Names

The service name in `whizbang.to.<service>` and in the consumer's own rule come from one normalizer (the same character
rules as `CommandInboxNaming.ServiceControlTopicFor`: lowercase, letters, digits, `.`, `-`, `_`). A mismatch here is the
one way Addressed could drop a message silently, so both sides call the same function and a test exercises awkward names
end to end (C9).

### 2.6 Size bounds

60 types at about 75 characters is about 4.5 KB; the `Applied` map for 20 services is under 1 KB, so a typical entry is
one 8 KB credit. Bounds:

- Advertisements above 8 KB are allowed (they cost more credits) up to a hard cap (default 128 KB, well under the 256 KB
  Standard message limit).
- Over the cap, the service advertises **namespaces instead of types** for its largest topics, marking `Complete` false.
  A namespace entry makes the service a recipient of everything on that topic: over-delivery, never loss.
- Directory size on a receiver is (services x entry size), about 100 KB for 20 services.

## 3. Handshake, the new-consumer gap and integrity

### 3.1 When a publisher trusts its directory ("settled")

A publisher stamps recipients only when its directory is **settled**; otherwise it sets `whizbang.broadcast`. Settled
means all of:

1. The directory has been loaded from the local table (not cold: first boot or a restored database is unsettled).
2. **Warm-up done:** since this process started, it has heard a fresh advertisement from every entry that was live at
   startup, or `Freshness` (3 x `AdvertiseInterval`) has passed, after which unheard entries count as silent.
3. **The pipeline is alive:** it has received some advertisement within `Freshness`. A stalled control subscription makes
   every type broadcast.

Silence never shrinks an entry (decided, D3). A consumer that is down still has a subscription that is queuing its
events, so publishers keep addressing it with its last known set.

### 3.2 A consumer that starts consuming a type (the gap)

A publisher cannot address a service whose new consumption it has not yet heard. The consumer closes that gap itself:

1. On growth (a deploy that consumes type T, a new absorbed namespace, a runtime registration), the consumer first adds
   a **bridge rule** to the affected subscription, then advertises generation g.
2. The bridge is a correlation rule on the marker `whizbang.addressed` (every stamping publisher sets it), so the
   subscription briefly receives every stamped message on that topic, as `ReceiveEverything` would. The receive gate
   discards the excess. (Per-type bridges were the alternative; decided, D5.)
3. Each publisher applies g and acknowledges it in its next advertisement: `Applied[consumer] >= g`.
4. The consumer removes the bridge when every **live** advertiser (heard within `Freshness`) has acknowledged g.

**A publisher that never comes back** does not hold the bridge open: it is not live, so it is not waited for. If it
does return, rule 2 of section 3.1 keeps it on broadcast until it has heard the consumer's current advertisement, so it
can never publish from a stale view. A publisher that is live but never acknowledges (a bug, or `Complete` false on its
side) keeps the bridge in place; a gauge shows the bridge age, and the cost is over-delivery on one subscription.

**Acknowledgment latency:** publishers re-advertise on applying a newer generation (debounced), so a bridge normally
clears in seconds; worst case about one `AdvertiseInterval`.

### 3.3 How integrity closes what is left

- **Types consumed for the first time** (history published before this service consumed them) are backfilled by the
  existing subscription-growth backfill. This is unchanged by Addressed.
- **Residual live gaps** (a handshake bug, the rollback window of section 3.4 option a) show up as a per-(tenant, type)
  deficit against the origin's checkpoint and are repaired by redelivery on the service's control inbox, which Addressed
  does not filter.
- **Caveat, weighed by the owner (decided, D6):** backfill is state-only. Perspectives rebuild, but business receptors
  and triggers do not re-fire for healed events. So integrity makes state whole, not side effects. That is why the
  handshake, not integrity, is the primary guarantee, and why Addressed requires integrity checkpoints to be on.

### 3.4 Publishers that do not stamp (mixed releases)

A message from a publisher on an older release carries neither `whizbang.to.*` nor `whizbang.broadcast`, so the two
correlation rules drop it. Correlation rules cannot express "property absent". The options were (decided as (c), D2):

- **(a) Two correlation rules plus a fleet gate.** The consumer removes its legacy rule (`$Default` or the exclusion)
  only when every service it can see (checkpoint origins and advertisers) advertises `ProtocolLevel` 1. Zero per-send
  charge. A later rollback of a publisher to a non-stamping release opens a loss window until the consumer sees the level
  drop and re-adds a catch-all, healed only by integrity (state-only).
- **(b) A third, permanent SQL rule:** `whizbang_addressed IS NULL` (the marker every stamping publisher sets). Unstamped
  messages always arrive. Costs ceil(N/20) credits per send on that topic, the same as `Exclude` or `ReceiveEverything`
  pay today; the receive saving is kept in full.
- **(c, decided) (b) by default, with an opt-out** once the fleet floor is a stamping release. The net rule also
  tells the consumer when it is safe to drop: a message that arrives without the marker increments
  `whizbang.addressed.unstamped_received{source_service}`, so "zero for a week" is an observable fact, not a guess.

## 4. Mode transitions

Every transition keeps the subscription a **superset** of what it needs at every instant: add rules first, remove the
old ones last, and never delete-then-create (the no-rule window the routing-pattern code already documents).

### 4.1 `ReceiveEverything` or `Exclude` to `Addressed`

1. Add `addressed-to-self` (correlation: `whizbang.to.<self>` = true) and `addressed-broadcast` (correlation:
   `whizbang.broadcast` = true). With option D2 (b) or (c), add `addressed-unstamped` (SQL: `whizbang_addressed IS NULL`).
   The legacy rule still matches everything it did, so nothing changes yet.
2. Advertise the topic in `AddressedTopics` with a new generation.
3. Wait for both gates: the handshake (every live advertiser acknowledged the generation) and, for D2 (a), the fleet
   gate. Also the **intra-service gate**: every live instance of this service runs a release that understands Addressed
   mode for this topic (heartbeat metadata level), so an older instance's resubscribe does not fight the removal.
4. Remove the legacy rule (`$Default` or `ExcludedEventTypes`). A 404 means another instance already removed it.

During step 3, an older instance of the same service that resubscribes may re-create its exclusion rule. That is a
superset and costs management calls, not messages; the intra-service gate exists to make it rare.

### 4.2 `Addressed` back to `ReceiveEverything` or `Exclude`

1. Add the target rule first (match-all or the exclusion rule).
2. Remove the Addressed rules. Leaving them would be harmless (correlation, no per-send charge) but untidy; they are
   removed.
3. Keep advertising. Publishers keep stamping; a subscription not in Addressed mode ignores the stamps.

### 4.3 Mixed fleets

| Publisher | Consumer subscription | Result |
|---|---|---|
| Stamps, settled | Addressed | Delivered when addressed or broadcast. |
| Stamps, unsettled | Addressed | Broadcast: delivered (over-delivery). |
| Does not stamp (older release) | Addressed, D2 (b)/(c) | Delivered by `addressed-unstamped`. |
| Does not stamp | Addressed, D2 (a) | Legacy rule kept by the fleet gate until every publisher stamps. |
| Any | `ReceiveEverything` or `Exclude` | Unchanged; stamps ignored. |

## 5. Credit budget

### 5.1 Management calls (10 credits each)

| Action | Calls per subscription | When |
|---|---|---|
| Switch to Addressed | 1 read + 2 or 3 creates + 1 delete = 4 or 5 | once |
| Resubscribe (deploy, recovery) | 1 read, or 0 with the #2826 provisioning cache | each subscribe |
| Consumption growth (bridge) | 1 create + 1 delete | per growth event, not per type |
| `Exclude`, for comparison | 1 read + 1 update per change of the consumed set | every deploy that changes the set |

100 subscriptions (20 services on 5 topics each) switching costs about 5,000 credits in total, five seconds of the
whole namespace budget if done at once. Rule work therefore goes through the #2826 single-flight path and is paced per
service; a throttled call leaves a superset and retries.

### 5.2 Per message

Each stamped recipient adds about 35 bytes (`whizbang.to.<service>` plus AMQP framing); the marker adds about 25. With
3 recipients that is about 130 bytes, which costs an extra credit only for a message within 130 bytes below a multiple of
8 KB: on average about 1.6 percent more send and receive credits, much less for small messages. The broadcast flag
replaces the list, so the worst case header is bounded by (services x 35 bytes), about 700 bytes for 20 services.

### 5.3 Worked example: 20 services, 60 event types

Assumptions, matching #2835: one topic carries 60 event types; all 20 services subscribe to it; each type is consumed
by 3 services on average (so each service consumes about 9 and would exclude about 51, roughly 3,900 characters); events
are under 8 KB; one credit to receive and one to complete per delivery.

| Mode | Send | Per-send rule charge | Deliveries x 2 | **Credits per event** | Events/s within 1,000 credits/s | Inbox rows per event |
|---|---|---|---|---|---|---|
| `ReceiveEverything` | 1 | ceil(20/20) = 1 | 20 x 2 = 40 | **42** | about 23 | 20 (17 stored as discards) |
| `Exclude` (this list is over 1,024 characters, so it is ignored) | 1 | 1 | 40 | **42** | about 23 | 20 |
| `Exclude`, if the list fitted | 1 | 1 | 3 x 2 = 6 | 8 | 125 | 3 |
| Addressed, two correlation rules (D2 a) | 1 | 0 | 6 | **7** | about 142 | 3 |
| Addressed with the unstamped net (D2 b, c) | 1 | 1 | 6 | **8** | 125 | 3 |
| Addressed, publisher unsettled (broadcast) | 1 | 0 or 1 | 40 | 41 or 42 | about 24 | 20 |

Directory overhead for the same fleet: 20 advertisements per minute, each 1 send plus about 1 rule charge plus 20
deliveries x 2, is about 840 credits per minute, **about 14 credits per second**. Change-driven publishing with a longer
heartbeat would cut it further.

## 6. Failure modes

Every row's worst case is over-delivery, except where marked; each names the test that locks it (section 9 gives the
test list).

| # | Failure | Behavior | Worst case | Lock |
|---|---|---|---|---|
| F1 | Publisher's directory is cold (first boot, restored database) | Broadcast every type | Over-delivery until warm | C3 |
| F2 | Publisher's control subscription stalls | Unsettled after `Freshness`: broadcast | Over-delivery | C3 |
| F3 | An advertisement is lost (TTL, throttle) | Next window resends; the consumer's bridge stays until acknowledged | Bridge lasts longer | C5 |
| F4 | A consumer is down for hours | Silence never shrinks: still addressed; its subscription queues | None | C4 |
| F5 | A consumer stops consuming T | T leaves the entry after `ShrinkDwell`; meanwhile the gate discards T | Over-delivery for the dwell | C4 |
| F6 | Rolling deploy of a consumer that adds T | Union keeps old types; T is bridged until acknowledged | Over-delivery while bridged | C5 |
| F7 | Publisher on a release that does not stamp, or rolled back to one | D2 (b)/(c): net rule delivers. D2 (a): fleet gate keeps the legacy rule; after the gate, a rollback window | (b)/(c) none. **(a) loss window, healed state-only by integrity** | C6 |
| F8 | A publish path that bypasses stamping | Stamping is a transport decorator, so no path bypasses it; a type it cannot read (a body-offload claim) is broadcast | Over-delivery | C7 |
| F9 | Service name normalized differently on the two sides | One normalizer for stamp and rule | Would be loss; prevented by construction | C9 |
| F10 | A receptor registered at runtime after startup | Registry change raises a new generation and a bridge | Over-delivery while bridged | C5 |
| F11 | A namespace newly absorbed | Namespace consumer; bridge until acknowledged | Over-delivery while bridged | C5 |
| F12 | Two instances of one service in different modes | Removal waits for the intra-service gate; an old instance re-adding its rule only adds | Extra management calls | C8 |
| F13 | Rule convergence fails part way (any call) | Add-before-remove: every prefix of the call sequence is a superset | Over-delivery | C8 |
| F14 | Management calls throttled during a switch | Single-flight, paced, retried; state stays a superset | Slower switch | C8 |
| F15 | An advertisement exceeds the cap | Largest topics advertised as namespaces, `Complete` false | Over-delivery | C10 |
| F16 | A type no one advertises | Stamped to no one; no Addressed subscription receives it; `ReceiveEverything` and `Exclude` subscriptions still do; a new consumer is protected by its bridge | None | C5 |
| F17 | Clock skew between services | Generations are counters; freshness and dwell use each service's own database clock, never a sender's timestamp | None | C11 |
| F18 | A publisher that never comes back | Not live, not waited for; on return it stays on broadcast until warm | None | C3, C5 |
| F19 | Integrity disabled on the consumer | Startup validation refuses Addressed without checkpoints (D6), or warns | (if allowed) residual gaps not healed | C12 |
| F20 | The subscription is deleted and auto-provisioned again (`$Default` comes back) | Convergence re-applies the Addressed rules, then removes `$Default` | Over-delivery until converged | C8 |

## 7. RabbitMQ parity

RabbitMQ has no credit budget, so the gain is fewer deliveries and fewer discard rows, and parity keeps local and
deployed behavior the same (today they differ: section 1).

- Keep publishing to the per-namespace **topic** exchange. Declare a **headers** exchange beside it
  (`<namespace>.addressed`) and bind it to the topic exchange with `#` (an exchange-to-exchange binding). Publishers do
  not change address, and an exchange's type cannot be changed in place anyway.
- A Addressed queue binds to the headers exchange with **one** binding: `x-match = any`, `whizbang.to.<self> = true`,
  `whizbang.broadcast = true`. The bridge is a second binding on `whizbang.addressed`.
- Headers matching cannot express "absent", so the unstamped net (D2 b, c) is the existing `#` binding on the topic
  exchange, kept until the fleet gate. RabbitMQ is used for development and tests, where fleets are one release, so this
  costs nothing in practice.
- Transition order is the same: bind the headers exchange first, unbind `#` last (`QueueUnbindAsync` of a missing
  binding is already a no-op there).
- Header values are typed in AMQP 0-9-1 tables; both transports stamp a boolean `true`, and one test per transport locks
  the type (C13).

## 8. Phasing and estimate

| Phase | Ships | Behavior change | Estimate |
|---|---|---|---|
| 0. Spike | Correlation filters on dotted property names (real namespace and emulator), SQL `IS NULL` on the marker, header byte cost measured, RabbitMQ exchange-to-exchange plus headers binding | None | 1 day |
| 1. Directory, dark | `KeepSet.Enumerate`, runtime registry enumeration and change event, `wh_keep_sets`, instance fingerprint in heartbeat metadata, the per-window advertiser with union and dwell, receive and store, in-memory index, metrics, and a report: "per type, who would receive it under Addressed" | None (advertisements only). Also the #2060 fleet keep-set, so cleanup can build on it. | 5 to 6 days |
| 2. Stamping, dark | Transport decorator stamping recipients, marker and broadcast; settled logic; counters for stamped, broadcast and unsettled | Extra headers only | 3 days |
| 3. Addressed on Service Bus | Filtering-mode value `Addressed`, rule convergence, bridges, handshake, fleet and intra-service gates, net rule | Opt-in per service | 5 to 6 days |
| 4. RabbitMQ parity | Headers exchange, bindings, transitions | Opt-in | 2 to 3 days |
| 5. Failure matrix | Integration matrix for F1 to F20, and the proposal page folded into the released pages | None | 3 days |

Docs ship with every phase, not at the end: each phase's PR has a companion docs-site PR covering what it ships (configuration keys, metrics, behavior), with each design choice linked to the test that locks it. The design as a whole is on the docs site as `proposals/addressed-delivery.md` from the plan's own PR.

About **19 to 22 engineering days**. Phases 1 and 2 can ship first, together, as one dark release: they change no
delivery, give the owner the "who would receive what" report and the projected credit saving per subscription from real
traffic, and give #2060 its fleet advertisement. Phase 3 then turns on per service. The command inbox could move from
SQL `LIKE` rules to exact-subject correlation rules independently (its patterns are exact subjects), removing its
per-send charge; that is a separate, small follow-up.

### 8.1 Phase 0 results (2026-12-06)

Run as explicit spikes: `AddressedDeliveryBrokerSpikeTests` (Service Bus emulator, RabbitMQ container) and
`AddressedDeliveryRealNamespaceSpikeTests` (a scratch Standard namespace; explicit, needs
`WHIZBANG_SERVICEBUS_SPIKE_CONNECTION`, deletes what it creates).

| Fact | Emulator | Real Standard namespace | RabbitMQ |
|---|---|---|---|
| Correlation rule on a dotted boolean property (`whizbang.to.<svc>` = true, `whizbang.broadcast` = true) admits exactly the matching messages | Not verifiable: the emulator stores the rule's values as strings ("True") and matched no application property at all | Yes; a string "true" is not admitted | Headers binding, `x-match = any` on boolean headers: yes; a string "true" is not admitted |
| `[whizbang.addressed] IS NULL` admits only unstamped messages | Yes | Yes | Not expressible (headers cannot test absence; section 7) |
| `whizbang_addressed IS NULL` (as section 3.4 first wrote it) | Admits everything: it names another property. **Corrected: the rule must bracket the dotted marker** | Not run | n/a |
| One subscription with to-self, broadcast and the SQL net admits addressed, broadcast and unstamped, nothing else | n/a | Yes | n/a |
| A hello on a dedicated control topic reaches every service's subscription; a reply to one service's control inbox reaches only that service | n/a | Yes | n/a |
| Header cost (batch size delta over a 174-byte message) | marker +27 B, marker and broadcast +48 B, marker and 3 recipients +116 B | Same: +27, +48, +116 | n/a |
| Exchange-to-exchange binding (topic `#` to headers) | n/a | n/a | Yes |

The per-send rule charge is not observable from a client: Standard namespaces expose no credit metric per send, so
section 5's figures remain the throttling page's arithmetic.

## 9. Design choices, reasons and the tests that lock them

Owner rule: each choice has a reason and a test that fails if it flips. Strict red/green; each test RED before its code.

| # | Choice | Reason | Test that fails if it flips |
|---|---|---|---|
| C1 | The advertised set is the receive gate's keep set, enumerated by one function | Two derivations drift; a type the gate keeps but the directory omits is a silent loss | `KeepSet_EveryCatalogType_AdvertisedIffTheGateKeepsIt` (all catalog types, both directions, including runtime registrations, tags, composites, absorbed namespaces) |
| C2 | Two fixed correlation rules per subscription, never changed on deploy | No length limit, no per-send charge, no deploy churn | `AddressedConvergence_SecondDeployWithDifferentConsumedSet_MakesNoRuleWrites` (fake admin client counts calls) |
| C3 | Unsettled means broadcast (cold, warming up, or stalled) | The only safe default for an unknown view | `Stamping_ColdDirectory_Broadcasts`, `Stamping_NoAdvertisementWithinFreshness_Broadcasts`, `Stamping_ReturnedPublisher_BroadcastsUntilHeardFromEveryLiveEntry` |
| C4 | Silence never shrinks an entry; shrink only on a live advertisement, after `ShrinkDwell` | A stopped consumer still has a queuing subscription; rolling deploys and rollbacks overlap | `Directory_SilentEntry_KeepsItsRecipients`, `Advertiser_TypeLeavesOnlyAfterDwell_OnTheDatabaseClock` |
| C5 | The consumer bridges its own growth and removes the bridge only on acknowledgment from every live advertiser | A publisher cannot address what it has not heard | `Bridge_AddedBeforeTheNewGenerationIsAdvertised`, `Bridge_RemovedOnlyWhenEveryLiveAdvertiserApplied`, `Bridge_NonLivePublisherIsNotWaitedFor` |
| C6 | An unstamped net rule by default (D2 c) | A non-stamping publisher must not lose messages; correlation cannot test absence | Integration (emulator): `UnstampedEventFromOlderPublisher_ReachesAAddressedSubscription`; `NetRule_RemovedOnlyWhenOptedOut` |
| C7 | Stamping is a transport decorator, not a step in `TransportPublishStrategy` | Five publish paths call `ITransport` directly; the decorator makes a bypass impossible (gravity) | Guard: `EveryRegisteredTransport_IsWrappedByTheStampingDecorator`; `Stamping_BodyClaimEnvelope_Broadcasts` |
| C8 | Rule changes are add-before-remove, gated by the intra-service and fleet gates, through the #2826 single-flight path | Every partial failure must leave a superset | Exhaustive: for each call index k in each transition, fail call k; assert the rule set still matches every message the target mode needs |
| C9 | One normalizer for `whizbang.to.<service>` and the consumer's rule | A one-character mismatch is a silent loss | `ServiceNameNormalizer_StampAndRuleAgree` over awkward names; integration with a mixed-case, punctuated service name |
| C10 | Over the size cap, advertise namespaces instead of types | Coarser is safe, truncated is not | `Advertisement_OverCap_FallsBackToNamespaces_AndMarksIncomplete` |
| C11 | Generations are counters; times are the receiver's database clock | Cross-host clocks disagree | `Directory_OlderGenerationWithNewerTimestamp_IsIgnored` |
| C12 | Addressed requires integrity checkpoints (D6) | Integrity heals what the handshake misses | `Startup_AddressedWithoutCheckpoints_Fails` |
| C13 | Stamp value is boolean true on both transports | Correlation and headers matching compare typed values | `AsbStamp_IsBooleanTrue`, `RabbitStamp_IsBooleanTrue`, and each transport's integration test matching it |
| C14 | The directory lives in each service's database, carried by control-topic advertisements | Services do not share databases; a central service is optional (#1474) | `Directory_SurvivesRestart_WithoutAnyAdvertisement` (warm load from the table) |
| C15 | Addressed applies to domain event topics only; framework and control topics keep their own rules | Control traffic has its own discard rules (#2091) and must reach services before the directory exists | `AddressedMode_ControlTopicSubscription_IsUnchanged` |
| C16 | Publishers stamp whenever the directory feature is on, whatever the consumers' modes | Removes an ordering dependency between publisher and consumer rollouts; the cost is about 130 bytes | `Stamping_NoAddressedConsumers_StillStamps` |

Coverage: 100% line and branch of new code, with numbers in the PR.

## 10. Decisions (owner, 2026-12-05)

Every recommendation was accepted on 2026-12-05. Each decision keeps its reasoning here and its locking test in
section 9, so a later change of mind has to change a test.

- **D1. Name: `Addressed` (option b).** "Directed" already means a message with an envelope `Target` (directed
  integrity traffic, the `FOREIGN_TARGET` discard, `TransportConsumerWorkerDirectedTargetTests`). The options were (a)
  keep `Directed` and disambiguate in docs, (b) `Addressed`, (c) `Stamped`. `Addressed` says what the publisher does and
  does not collide. Locked by the filtering-mode enum's value name and its configuration-binding test (phase 3), and by
  the property names `whizbang.addressed` and `whizbang_addressed` in C6.
- **D2. Publishers that do not stamp: option (c).** A third SQL safety rule, `whizbang_addressed IS NULL`, is present by
  default and removable by an opt-out once `whizbang.addressed.unstamped_received` stays at zero. Reason: (a) two
  correlation rules plus a fleet gate leaves a rollback loss window that integrity heals only as state; (b) a permanent
  rule never drops the cost of about one credit per send per 20 subscriptions even when the fleet no longer needs it.
  (c) is never-loss by default with an observable exit. Locked by C6.
- **D3. Entry expiry: option (a), with (b) available.** Silence never shrinks an entry; a service gone for good is retired
  by an operator command. Automatic retirement after a long silence (for example 7 days) exists and is off by default.
  Reason: expiring a silent entry would stop addressing a consumer that is merely down while its subscription queues,
  which is a loss. Option (c), retiring when the subscription no longer exists, was rejected because it costs a
  management read per check. Locked by C4, plus `Directory_AutomaticRetirement_IsOffByDefault`.
- **D4. Where the directory lives: option (a).** Control-topic advertisements, stored in each service's database. Reason:
  riding `IntegrityCheckpoint` (b) ties delivery to integrity's settings and enlarges a hot message; a central service
  (c) is optional (#1474). Locked by C14.
- **D5. Bridge granularity: option (a).** One temporary marker rule per subscription per growth event (2 management
  calls; the topic is over-delivered for seconds). Reason: constant management cost, and absorbed namespaces need it
  anyway; per-type rules (b) cost 2 calls per type. Locked by C5.
- **D6. Require integrity: option (a).** Addressed mode refuses to start without integrity checkpoints. Reason: integrity
  heals what the handshake misses. Accepted with the caveat that healed events are state-only: receptors do not re-fire.
  Locked by C12.
- **D7. Defaults: option (a).** The directory and stamping are on by default (dark: they change no delivery); Addressed
  mode is opt-in per service. Reason: turnkey, at about 14 credits per second for 20 services, and publishers are ready
  before any consumer opts in. Locked by C16, plus `Defaults_DirectoryAndStampingOn_AddressedModeOff`.
- **D8. Release: phases 1 to 3 in 1.0; RabbitMQ parity (phase 4) later.** Reason: Service Bus is the production
  transport, and phase 1 is the #2060 advertisement that 1.0 already needs.
- **D9. Tracking: one new issue for Addressed delivery (phases 0 to 5).** Phase 1 also closes the advertisement part of
  #2060.
