# Addressed delivery: publishers address events, subscriptions keep two fixed rules (#2835 stage 2): design note

Status: DECIDED (owner, 2026-12-05; revised 2026-12-06, section 11: an event-driven handshake replaces the periodic
advertisement). Direction approved on 2026-12-05, and every recommendation in section 10 accepted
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

The publisher learns recipients from a **consumer directory**: services exchange what they keep at the receive
boundary (consumed, absorbed, runtime-subscribed) in a handshake when one starts or changes, and every service stores what the others sent in its own
database. When a publisher's view cannot be trusted, it sets `broadcast`. When a consumer starts consuming a new type, it
holds a temporary bridge rule until every live publisher has acknowledged its new set. Integrity's checkpoint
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

Revised 2026-12-06 (section 11): the directory is filled by an event-driven **handshake** on a dedicated control topic,
not by a periodic advertisement. Nothing in this section polls.

### 2.1 What a service exchanges: its keep set and its hash

**The keep set is the receive gate, enumerated.** It is exactly the set of types for which `ReceiveConsumerGate.Keeps`
answers true, plus the absorbed namespaces: compile-time consumers (receptors, perspectives, lifecycle receptors, tag
consumers per stage 1, the composite fan-out, the collective sink), runtime event subscriptions, and runtime-registered
receptors.

- The runtime receptor registry has an enumeration and a change notification (the types it holds, raised on `Register`
  and `Unregister`). Generic registration already names the type, so no reflection is needed.
- One function, `KeepSetEnumerator.Enumerate`, produces the set. The receive gate and the directory cannot disagree
  because a test checks every catalog type both ways (C1 in section 9).
- The **keep-set hash** is the set's fingerprint (`KeepSet.Fingerprint`: 32 hex characters of a SHA-256 over the sorted types and namespaces).
  Two services compare hashes, never sets; a set travels only when the hashes differ.
- A **generation** (a counter the service's database moves whenever its set changes) orders two sets from one service,
  so a late copy of an older set never replaces a newer one (C11).

### 2.2 From instances to one service entry

Each instance computes its own keep set at startup and on every runtime registration change, and records it once,
deduplicated by fingerprint (`wh_keep_sets`; every instance of one release shares one row), with its protocol range
(`wh_instance_keep_sets`). The heartbeat is not touched.

The service's set is rebuilt in its database whenever an instance records a set (start, a runtime change) and when a
pending shrink comes due:

- **Union** of the keep sets of all live instances, so a rolling deploy never shrinks the entry while old and new
  instances overlap.
- **Shrink only after a dwell.** Each member carries a "last kept at" time (database clock). A member no live instance
  keeps leaves only after `ShrinkDwell` (default 15 minutes), which covers a rolling deploy followed by a rollback.
  Growth is immediate. The rebuild returns when the next pending shrink comes due, and the maintainer instance arms one
  timer for it (an event at a known time, not a poll).
- The rebuild runs under the service row's lock and moves the generation when the set changed, and reports whether
  **this** call moved it: exactly one instance sees each change, and that instance tells the fleet (section 2.3, "types
  changed").
- The service records its own entry in its own directory too, since a service can consume what it publishes.

### 2.3 The handshake (decided 2026-12-06)

The directory travels on a dedicated framework topic, `whizbang.addressed-delivery`, and is stored in each service's own
database (D4 still holds: control topic plus own database). Each service has one subscription on the topic, shared by
its instances, with two fixed correlation rules, provisioned once and never changed:

- `addressed-to-self`: `whizbang.to.<self>` = true (boolean), the reply addressed to this service;
- `addressed-broadcast`: `whizbang.broadcast` = true, a hello or a fleet notice.

No inbox rows and no receptors: a dedicated listener reads the topic, and also checks the addressee in the payload,
because the Service Bus emulator and RabbitMQ deliver every message to every subscription (phase 0) and a stray copy
must be ignored, never acted on.

The messages (each `[PinnedId]`, additive JSON, carrying the sender's service and its protocol range):

| Message | Sent by | Addressed | Carries |
|---|---|---|---|
| `AddressedDeliveryHello` ("I am here") | the maintainer instance of a starting service; any service redoing an exchange | broadcast, or one service | its keep-set hash and generation; the hash it holds for each peer (`Held`) |
| `AddressedDeliveryHere` ("we are here") | whichever instance of a live service receives the hello | the hello's sender | its own hash and generation; the hash it now holds for the sender; its keep set only when the hello showed the sender holds a different hash for it; whether it needs the sender's set |
| `AddressedDeliveryKeepSet` | a service whose set a peer asked for, or whose set changed | the asker, or broadcast ("my types changed") | its hash, generation and set |
| `AddressedDeliveryRetired` / `AddressedDeliveryRetirementApplied` | the operator's retire call / each service applying it | broadcast / the retiring service | the retired service, a retirement id |

The flow:

1. **Start.** The instance that holds the service's maintainer role (the existing role election; every instance when
   role assignment does not manage that duty) subscribes, rebuilds the service's set and broadcasts a hello. A new
   holder after a rolling deploy says hello again; a holder already in office says nothing more.
2. **Reply.** Each live service answers once: its subscription is shared by its instances, so the broker hands the hello
   to one of them, and that instance replies "here" to the sender, addressed `whizbang.to.<sender>` = true.
3. **Sets move only when hashes differ.** The hello says which hash the sender holds for each peer, so a peer includes
   its set in its reply only when that hash differs; the reply says whether the peer needs the sender's set, and the
   sender then sends it to that peer alone. A rolling deploy with an unchanged hash moves only the hello and the replies.
4. **Store and reload.** Each receiver writes the peer's entry with its hash to its own database and signals its
   instances on the signal bus, and each instance reloads its in-memory directory. No instance polls.
5. **Types changed.** When a runtime registration changes what an instance keeps, it records its set; the instance whose
   rebuild moved the service's generation broadcasts the new set (debounced), and each service that stores it replies
   "here" with the hash it now holds (the acknowledgment phase 3's bridge removal waits for).
6. **Drift net, no new traffic.** Each integrity checkpoint carries its sender's keep-set hash (`DirectoryHash`). A
   receiver whose stored hash for that service differs redoes the exchange with it (a hello addressed to it), at most
   once per `HandshakeTimeout` per peer. The integrity rule-semantics version does not move: the field is additive and
   is not part of any rule.
7. **A service that is down** receives the hello from its subscription when it returns and answers then; its entry
   meanwhile keeps its last set (silence never removes an entry).
8. **Retirement is fleet-wide.** One retire call removes the entry here, broadcasts a retired notice, each service
   applies it and replies, and the call reports how many confirmed within `HandshakeTimeout`. Silence never removes an
   entry, so automatic retirement after a silence is gone (a quiet service is not a gone one).
9. **Kinds.** Each directory row has a kind: `consumed` (the keep set) now; `authored` is allowed by the table and unused
   until #2059.

Why not the alternatives: a periodic advertisement costs credits forever to say "nothing changed" (about 14 per second
for 20 services) and needs freshness timers that read silence as a fault; a shared table assumes services share a
database, which they do not; a central service is the optional #1474 path; riding `IntegrityCheckpoint` with the whole
set would enlarge a hot message, so it carries only the 32-character hash.

### 2.4 Mixed releases (wire versioning)

- Each message carries the sender's protocol range (`ProtocolMin`, `ProtocolMax`); the receiver uses the highest version
  both support, the #2615 pattern. This release speaks 1 to 1. A range that does not overlap is counted
  (`whizbang.addressed.handshake.received{outcome="incompatible"}`) and ignored; a missing range reads as 1 to 1.
- A service on a release without the feature never subscribes to the topic and never answers; the other services keep
  its last entry, if any, and a publisher addresses it by that.
- A publisher on a release that does not stamp is the hard case. It is handled at the subscription, not the directory:
  section 3.4.

### 2.5 Names

The service name in `whizbang.to.<service>` and in the consumer's own rule come from one normalizer
(`CommandInboxNaming.NormalizeServiceName`: lowercase, letters, digits, `.`, `-`, `_`). A mismatch here is the one way
Addressed could drop a message silently, so both sides call the same function and a test exercises awkward names end to
end (C9).

### 2.6 Size bounds

60 types at about 75 characters is about 4.5 KB, so a typical set is one 8 KB credit. Bounds:

- Sets above 8 KB are allowed (they cost more credits) up to a hard cap (`MaxKeepSetBytes`, default 128 KB, well under
  the 256 KB Standard message limit).
- Over the cap, the service sends **namespaces instead of types** for its largest topics, marking the set incomplete. A
  namespace entry makes the service a recipient of everything on that topic: over-delivery, never loss.
- Directory size on a receiver is (services x set size), about 100 KB for 20 services.

## 3. Handshake, the new-consumer gap and integrity

### 3.1 When a publisher trusts its directory ("settled")

A publisher stamps recipients only when its directory is **settled**; otherwise it sets `whizbang.broadcast`. Settled
means both of:

1. The directory has been loaded from the local table (not cold: first boot or a restored database is unsettled).
2. **Warm-up done:** since this process started, every entry the table held at start has been heard (a reply, a set,
   a hello), or `HandshakeTimeout` (default 30 s) has passed. A starting maintainer's hello makes every live peer answer,
   so warm-up normally ends within one round trip; a peer that is down holds it to the timeout.

There is no "stalled" state any more: without periodic traffic, silence says nothing about the pipeline. A control
subscription that stopped delivering is caught by the drift net instead (section 2.3, step 6): the next checkpoint from a
service whose set changed shows a hash this service does not hold.

Silence never shrinks an entry (decided, D3). A consumer that is down still has a subscription that is queuing its
events, so publishers keep addressing it with its last known set.

### 3.2 A consumer that starts consuming a type (the gap)

A publisher cannot address a service whose new consumption it has not yet heard. The consumer closes that gap itself:

1. On growth (a deploy that consumes type T, a new absorbed namespace, a runtime registration), the consumer first adds
   a **bridge rule** to the affected subscription, then sends its new set ("types changed", or its hello on a deploy).
2. The bridge is a correlation rule on the marker `whizbang.addressed` (every stamping publisher sets it), so the
   subscription briefly receives every stamped message on that topic, as `ReceiveEverything` would. The receive gate
   discards the excess. (Per-type bridges were the alternative; decided, D5.)
3. Each publisher stores the set and replies "here" with the hash it now holds: the acknowledgment.
4. The consumer removes the bridge when every service in its directory has acknowledged the new hash, or after a bound
   (phase 3 decides it) for services that do not answer: a service that is down cannot publish, and when it returns its
   own hello brings it the new set before its warm-up ends.

**Acknowledgment latency:** one broker round trip, so a bridge normally clears in seconds.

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

Directory overhead for the same fleet, as first designed (a periodic advertisement): 20 advertisements per minute, each 1 send plus about 1 rule charge plus 20
deliveries x 2, is about 840 credits per minute, **about 14 credits per second**. Change-driven publishing with a longer
heartbeat would cut it further.

## 6. Failure modes

Every row's worst case is over-delivery, except where marked; each names the test that locks it (section 9 gives the
test list).

| # | Failure | Behavior | Worst case | Lock |
|---|---|---|---|---|
| F1 | Publisher's directory is cold (first boot, restored database) | Broadcast every type | Over-delivery until warm | C3 |
| F2 | Publisher's control subscription stalls | No periodic traffic to miss; the next checkpoint from a changed peer shows a hash it does not hold and redoes the exchange | Stale view until the next checkpoint (over-delivery to old recipients; a new consumer is bridged in phase 3) | C18 |
| F3 | A handshake message is lost (TTL, throttle, a Hold) | The drift net redoes the exchange on the next checkpoint; the consumer's bridge stays until acknowledged | Bridge lasts longer | C5, C18 |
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
| F15 | A keep set exceeds the cap | Largest topics advertised as namespaces, `Complete` false | Over-delivery | C10 |
| F16 | A type no one keeps | Stamped to no one; no Addressed subscription receives it; `ReceiveEverything` and `Exclude` subscriptions still do; a new consumer is protected by its bridge | None | C5 |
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
| 1. Directory, dark | `KeepSet.Enumerate`, runtime registry enumeration and change event, `wh_keep_sets`, the service's set as the union of live instances with a dwell, the handshake on its own control topic (section 2.3), receive and store, in-memory index, the checkpoint's keep-set hash, fleet-wide retirement, metrics, and a report: "per type, who would receive it under Addressed" | None (handshake traffic only). Also the #2060 fleet keep-set, so cleanup can build on it. | 5 to 6 days |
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
| (2026-12-06 shape) One control topic, each subscription with `addressed-to-self` and `addressed-broadcast` correlation rules and no match-all: a broadcast hello reaches every service, a reply addressed to one service reaches it alone, an unaddressed message reaches none | n/a (the emulator matches no application property) | Yes | n/a (the listener filters on the payload) |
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
| C3 | Unsettled means broadcast (cold or warming up) | The only safe default for an unknown view | `Stamping_ColdDirectory_Broadcasts`, `Directory_WarmsUp_UntilEveryEntryHeldAtStartIsHeard_OrTheTimeout` |
| C4 | Silence never shrinks an entry; a service's own set shrinks only after `ShrinkDwell` | A stopped consumer still has a queuing subscription; rolling deploys and rollbacks overlap | `Directory_SilentEntry_KeepsItsRecipients`, `Build_TypeLeavesOnlyAfterDwell_OnTheDatabaseClock` |
| C5 | The consumer bridges its own growth and removes the bridge only on acknowledgment (phase 3) | A publisher cannot address what it has not heard | `Bridge_AddedBeforeTheNewGenerationIsAdvertised`, `Bridge_RemovedOnlyWhenEveryLiveAdvertiserApplied`, `Bridge_NonLivePublisherIsNotWaitedFor` |
| C6 | An unstamped net rule by default (D2 c) | A non-stamping publisher must not lose messages; correlation cannot test absence | Integration (emulator): `UnstampedEventFromOlderPublisher_ReachesAAddressedSubscription`; `NetRule_RemovedOnlyWhenOptedOut` |
| C7 | Stamping is a transport decorator, not a step in `TransportPublishStrategy` | Five publish paths call `ITransport` directly; the decorator makes a bypass impossible (gravity) | Guard: `EveryRegisteredTransport_IsWrappedByTheStampingDecorator`; `Stamping_BodyClaimEnvelope_Broadcasts` |
| C8 | Rule changes are add-before-remove, gated by the intra-service and fleet gates, through the #2826 single-flight path | Every partial failure must leave a superset | Exhaustive: for each call index k in each transition, fail call k; assert the rule set still matches every message the target mode needs |
| C9 | One normalizer for `whizbang.to.<service>` and the consumer's rule | A one-character mismatch is a silent loss | `ServiceNameNormalizer_StampAndRuleAgree` over awkward names; integration with a mixed-case, punctuated service name |
| C10 | Over the size cap, send namespaces instead of types | Coarser is safe, truncated is not | `KeepSet_OverCap_FallsBackToNamespaces_AndMarksIncomplete` |
| C11 | Generations are counters; times are the receiver's database clock | Cross-host clocks disagree | `Directory_OlderGenerationWithNewerTimestamp_IsIgnored` |
| C12 | Addressed requires integrity checkpoints (D6) | Integrity heals what the handshake misses | `Startup_AddressedWithoutCheckpoints_Fails` |
| C13 | Stamp value is boolean true on both transports | Correlation and headers matching compare typed values | `AsbStamp_IsBooleanTrue`, `RabbitStamp_IsBooleanTrue`, and each transport's integration test matching it |
| C14 | The directory lives in each service's database, carried by the control-topic handshake | Services do not share databases; a central service is optional (#1474) | `Directory_SurvivesRestart_WithoutAnyHandshake` (warm load from the table) |
| C17 | A set travels only when the hashes differ | A rolling deploy with an unchanged set must cost a hello and its replies, nothing more | `Hello_WithTheHashThePeerHolds_IsAnsweredWithoutTheSet`, `Hello_WithAStaleHeldHash_IsAnsweredWithTheSet_AndAnUnknownSenderIsAskedForIts`, `TwoServices_ExchangeTheirSets_AndARestartWithAnUnchangedSetMovesOnlyHelloAndReply` |
| C18 | The checkpoint carries the sender's keep-set hash; a mismatch redoes the exchange | A lost message or a stalled subscription must heal with no periodic traffic | `Checkpoint_WithAHashThisServiceDoesNotHold_RedoesTheExchange` |
| C19 | A reply is addressed to its asker only, by the same normalizer as the stamp | A broadcast reply would cost every service a delivery per reply | `TwoServices_ShakeHandsOnTheirOwnTopic_AndEachAddressesWhatTheOtherKeeps`, `Subscribe_AnAddressedRecipient_GetsTheTwoCorrelationRules_BeforeTheMatchAllGoes`; real namespace: `TheControlTopicRules_AdmitAHelloAtEveryService_AndAReplyAtItsAddresseeAlone` |
| C20 | Retirement is a fleet notice whose call counts the confirmations; silence removes nothing | One operator act must reach every service, and its reach must be visible | `Retire_BroadcastsANotice_AndCountsEachServicesConfirmation`, `Retire_ConfirmationsThatDoNotCome_AreWaitedForOnlyUntilTheTimeout` |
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
  by an operator command, fleet-wide since 2026-12-06 (section 11). Automatic retirement after a long silence was
  available and off by default; the handshake withdrew it, because a service that changes nothing is silent by design.
  Reason: expiring a silent entry would stop addressing a consumer that is merely down while its subscription queues,
  which is a loss. Option (c), retiring when the subscription no longer exists, was rejected because it costs a
  management read per check. Locked by C4 and C20.
- **D4. Where the directory lives: option (a).** The control topic (since 2026-12-06 a handshake, section 11), stored in each service's database. Reason:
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

## 11. Decision record: the handshake replaces the periodic advertisement (owner, 2026-12-06)

Decided after phase 0 ran on a real namespace. Each point replaces what sections 2 and 3 said before the revision.

1. **A starting service says hello.** Its maintainer instance (the existing role election, reused; every instance when
   role assignment does not manage the duty) broadcasts "I am here" on a new dedicated topic,
   `whizbang.addressed-delivery`: service, protocol range (negotiated as #2615 negotiates rule versions), keep-set hash.
2. **Each live service answers once, on the same topic, addressed** with `whizbang.to.<new service>` = true (boolean),
   option (b): each service's subscription has two fixed correlation rules, "to me" and "broadcast", provisioned once.
   No inbox rows and no receptors for handshake traffic: a dedicated listener reads the topic. Option (a), a reply to the
   new service's command inbox, was rejected: it would put framework traffic in the inbox and its allow-list.
3. **Sets move only when hashes differ** (consumed, absorbed and runtime-subscribed; the table also allows `authored`).
   A rolling deploy with an unchanged hash moves only hello and reply.
4. **Each service persists the directory per peer with the hash** in its own database; the signal bus tells every
   instance to reload. No polling.
5. **A runtime keep-set change sends "my types changed"**: step 3 without a restart.
6. **Drift net with no new traffic:** the integrity checkpoint carries the sender's keep-set hash; on a mismatch the two
   services redo the exchange. The integrity rule-semantics version does not move.
7. **A service that is down** gets the hello from its subscription when it returns and answers then.
8. **The directory table allows an `authored` kind now**, unused until #2059.
9. **Retirement is fleet-wide:** one retire call broadcasts a retired notice, each service applies it and replies, and
   the call reports how many confirmed. Silence never removes an entry; automatic retirement is withdrawn.
10. **Stamping stays dark:** no subscription rule changes on event topics in this phase.

What it removes from the 2026-12-05 design: the advertisement window and `AdvertiseInterval`, the freshness window and
the `Stalled` state, the `Applied` map (the reply carries the hash it holds instead), `AddressedTopics` (phase 3 adds
what it needs), and automatic retirement after a silence. Consequences for section 5.3: the steady-state directory cost
is zero credits per second; a deploy of one service costs one hello plus one reply per service (plus one set per peer
when its hash changed).

Implementation notes (phase 1, as built):

- The reply comes from whichever instance of the live service the broker hands the hello to; the subscription is shared,
  so that is exactly one per service. Only the hello (and the retire notice) needs the role: it is what a deploy of
  many instances must not repeat.
- "Types changed" is sent by the instance whose rebuild moved the service's generation (the database decides under the
  row lock), so one change is announced once, whichever instance made it.
- The listener checks the addressee in the payload as well as the broker rules, because the emulator and RabbitMQ do not
  apply the rules.

## 12. Follow-ups that may read this directory

- Integrity's known origins (#2867, `wh_integrity_known_origins`) may later read the directory: every service in it is a
  known origin, with its last-heard time, instead of a separate list fed by checkpoints alone.
- Silent-origin forgetting (#2866) may later use the directory's retirement: an origin retired fleet-wide is forgotten,
  and silence alone never forgets one, the rule this directory already follows.
- #2059 (authored types) fills the `authored` kind.
