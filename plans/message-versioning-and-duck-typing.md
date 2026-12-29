# Plan: message versioning and duck typing

**Status:** phase 0 done 2026-12-28 (findings below); 1a (#3389) in progress; phases 1 to 6 not started. Issues: #3370 (phase 0), #3389 (1a), #3371, #3372, #3373, #3374, #3375, #3376 (phase 6); #2837 is answered by phase 4.

**Outcome that matters most:** services that share one Contracts assembly can each deploy only when their own logic changes. One service can change a message while older services keep running and still understand it.

**How:** one shared step decides which C# type a message becomes, before any code that needs a type. Versioning and duck typing both plug into it.

## Why SchemaVersion doesn't exist
- It was planned with the type fingerprint work (July 16) and left to an "event versioning phase". Both tracking issues (#1074, #1099) were closed October 4, and no open issue was found for that phase.
- Built: a shape hash per type, `wh_type_definitions` with a `schema_version` column (always 0), a history of shape changes, converters for stored events, and a warning when a shape changes.
- Missing: the `[SchemaVersion]` attribute, a version on each message and stored event, converters for commands, and any action when a shape changes.
- The shape hash covers top-level properties only, so nested changes go unseen.
- The envelope's existing `v` is the envelope's own version, not the message's. Don't reuse it.

## Design
1. **Identity:** `[PinnedId]` if present, otherwise the type name. Never the shape alone: `OrderApproved` and `OrderCancelled` can have identical fields.
2. **Version:** `[SchemaVersion(n)]`; no attribute means 1. Rows stored before this have no version and read as they do today, with no backfill.
3. **Contract hash:** identity + version + full nested shape. It travels on the envelope.
4. **Hash match is the fast path, not the rule.** One added optional field changes the hash, so a different hash leads to a field compatibility check, with the result cached per hash.
5. **Duck type:** a local type declares what it stands for, e.g. `[RepresentsMessage("Sales.OrderPlaced", Version = 1)]`. An old version can be declared the same way, so both features share one mechanism.
6. **Which type wins:** the real type if this service has it. Two local types claiming the same message and version is a build error, or a startup error across assemblies.
7. **Compatible means:** every required field exists with a compatible type. Extra fields are ignored and missing optional ones take their default. Refuse if a `[Protected]` field would lose its protection or the stream ID doesn't line up.
8. **The original name and payload are always what we store.** Derived IDs, integrity digests, redelivery and routing depend on the name. A duck type is for reading only.
9. **Event rows link to a stored type definition.** `wh_type_definitions` already has one row per type and shape with an integer ID; it gains the contract hash and full field list, and each event row stores that ID.
   - Costs the same 4 bytes as a version number, but identifies the exact shape as well as the version. This replaces the July proposal's version-only column.
   - The ID is looked up in memory, never per write. A shape seen for the first time is registered once, outside the claim and inbox hot paths.
   - No enforced foreign key, to avoid a check on every insert. Definitions still in use are never deleted.
   - **Shared ID across services and archives:** the contract hash, built from `[PinnedId]` when present, so it matches everywhere and survives renames. Without a pin it uses the type name, so a rename changes it.
   - `[PinnedId]` can't be the ID by itself: it names the type, and stays the same across versions and shapes. Messages, archives and redelivery carry the pin, version and hash.
   - The integer on event rows is only a local 4-byte shortcut to that shared ID, which would take 16 bytes or more per row.
   - Older rows have no ID and read as they do today.
10. **Rolling upgrades use message contracts by default, not the app's assembly version.** Each instance records the contracts (key, version, hash) it can read and write.
   - **Independent deploys (required):** this applies between services, not only between instances of one service. An older service keeps running, and newer messages are translated to a version it can read.
   - **Sender side:** it writes one payload that suits every version still in use, and keeps writing a field past its `Through` version until no running service needs it. Each service's published contracts say which versions those are.
   - **Reader side:** it ignores fields it doesn't know and fills in missing ones from defaults or a converter.
   - If neither side can bridge a change, only those messages wait for a reader that can handle them. They are never dropped or dead-lettered for it, and the wait raises an alert.
   - The developer chooses how messages match, per service or per type: key + version, key + shape, or both. *Proposed default: key + version, with the shape checked as a safety net.*
   - **Limit:** this covers messages, not tables. Database changes keep their own check, which already compares content first (#2553), and W!'s own migrations are still ordered by library version.
   - App version stays as a label in logs and status, and as the fallback when an instance records no contracts.
   - Code involved: `UpgradeOrder`, `StandbyWatcher`, `StartupStandDown`, `ApplicationVersion`, `HeartbeatWorker`, `FleetVersions`, `SchemaRollback`.
11. **Versions on fields, within one type.** One repeatable attribute, `[InVersions(From = , Through = , Name = )]`, lets one class describe every version. Both ends are inclusive and every part is optional. Each version it implies gets its own contract hash and stored definition, as if it were a separate type.
   - Added in 3: `[InVersions(From = 3)]`. Last used in 4: `[InVersions(Through = 4)]`. Both: `[InVersions(From = 3, Through = 4)]`.
   - The type's current version is the highest one its attributes imply. `Through = 4` implies version 5 exists, because that's where the field is gone.
   - **Renamed fields:** `[InVersions(From = 1, Through = 2, Name = "CustomerName")]` on the field now called `BuyerName`, which uses its own name from version 3 on. Repeat it for several renames. Each version's hash uses the name it had then.
   - Reading picks the name for the message's version. Sending writes both the old and new names while any running service still needs the old one.
   - Suits added, removed and renamed fields. For a changed type or meaning, sunset the old field and add a new one, or use a separate type with a converter.
   - Build errors: an added field with no default and not nullable, a `Through` before its `From`, overlapping ranges on one field, two fields using one name in the same version, or a breaking change to an already published version.
   - Developers can use whole-type versions, field versions or both.
12. **In-memory mediation is untouched.** A message handled in the same process already has its real C# type, so it skips all of this: no resolver call, hash, version check or serialization.
   - The resolver runs only where a message is turned into or read from stored or sent data: broker, inbox, outbox, event store and archive.
   - Contract details are worked out at build time and attached only when a message is serialized. A message that is both handled locally and sent pays only on the sending side.
   - Duck types don't apply to in-process dispatch. The real type is present there, and it always wins.
   - Locked by tests: the in-memory path makes no resolver calls and allocates no more than it does today.

## Places tied to a C# type or type name
From a read-only sweep at `73956a5ff`; recheck before editing. There is no single lookup today.

**Lookups to move behind the shared resolver**
- `JsonContextRegistry` name map: transports, inbox, outbox, offloaded bodies
- `EventTypeMatchingHelper`: event store reads, tags, audit, integrity
- `MultiPassMessageTypeBinder`: Service Bus only; RabbitMQ has no equivalent
- `$type` map for typed composites
- SQLite event store: tries each type until one fits
- Typed `ReadAsync<T>`: ignores the stored name

**Name matches that must also learn "X is read as Y"**
- Receive gate: `ReceiveConsumerGate`, generated `HasAnyConsumer`
- Subscriptions: `TransportSubscriptionBuilder`, `NamespaceInboxStrategy`, `ConsumerDirectory`. Otherwise a duck type in another namespace never receives the message.
- SQL fan-out through `wh_message_associations`: `_emit_event_store_chain`, `_wh_emit_received_events`
- Rebuild and rewind: `PerspectiveRebuilder`, `PerspectiveWorker`, and #2837's new "read through a converter" kind
- Flags and lifetimes: `EventMarkerResolver`, `EphemeralModeResolver`
- Per-child type names in composites and redelivery: `CompositeInboxFanout`, `RedeliveryPump`

**No change expected if the type is resolved first:** receptor dispatch, stream ID extraction, perspective apply switches.

**Traps**
- `TransportConsumerWorker` (about line 1528) re-serializes the payload from the resolved type. With a duck type that would permanently drop the sender's extra fields.
- `InboxDispatchWorker` recognizes an unresolved type by its error text.
- Likely existing bug: renamed types may be skipped when reading for a rebuild, because the event store lookup has no former names. Prove it with a failing test first.

## Phases (all in one PR, released together; failing tests first)
Red then green for every behavior, analyzers, build option, CLI and CI check included: the test is run and seen to fail for the expected reason before the code exists, and committed first, so the history shows both. A guard test, which passes from the start, is proven by breaking what it guards.

0. **Prove what blocks independent deploys today.** Run two services on different Contracts builds and change a message. Most W! matching already ignores the assembly version, so find the real blockers: W!, the app's build and deploy pipeline, or both.
   - **1a. Keep what was sent (#3389), before phase 1:** the inbox row, offloaded bodies, composite children and dead letter bodies hold the sender's payload, not this build's reading of it. Types with protected members are still serialized, which encrypts them.
1. **Shared resolver:** move all six lookups behind it with no behavior change except the rename fix. Add a guard test that fails when new code bypasses it, and record the in-memory path's timings and allocations first as the baseline.
2. **Versioning:** the type and field attributes, full nested shape and stored field list, version and hash on the envelope, definition ID on event rows, converters for commands. A breaking change without a version bump fails the build, checked against a committed ledger.
3. **Duck typing, reading:** the attribute, compatibility check, conflict errors, and a metric and log for each refusal.
4. **Duck typing, delivery:** gate, subscriptions, SQL associations, rebuild and rewind.
5. **Independent deploys and rolling upgrades:** publish each service's contracts, write payloads older services can read, base the keep-serving decision on contracts, and hold only messages nobody can bridge. Also tell the application's pipeline which services a message change reaches, so it can stop releasing every service together. Done when the phase 0 test passes in both directions, old to new and new to old. Needs phase 2; also uses duck types once phases 3-4 land.
6. **Docs and proof:** docs pages, mixed-version rolling deploy tests, and before/after timings on the claim, inbox and in-memory paths, with no extra writes.

## Decisions for Phil
1. **Decided (2026-12-28):** all phases, duck typing included, are in 1.0.
2. **Decided (2026-12-28):** senders don't have to opt in, because the reader names the exact message. A sender can opt out.
3. **Replaced by decision 8 (2026-12-29).** Was: only breaking changes need a version bump. A compatible change, such as an added optional field, gets a new hash and definition under the same version.
4. **Decided (2026-12-28):** a reader that has never seen a shape checks required fields on the first message per hash. Phase 5 adds services publishing their shapes ahead of time. In-memory mediation must not be affected (design point 12).

5. **Decided (2026-12-28):** the stripped fields are fixed on their own, before phase 1 (#3389).
6. **Decided (2026-12-28):** a message without a required field is refused only when it is read as a duck type. For a real type, adding a required field is a breaking change that needs a version bump and a converter, so stored events never start failing on replay.
7. **Decided (2026-12-28):** phase 1 starts with these changes, once the sessions it overlaps with have been asked. They have: the RabbitMQ receive path waits for #3347; `NormalizeTypeName`'s output must not change (digests compare per type name, and SQL has the same rule); new migrations are numbered above 1835; names resolve only through generated, registered tables, and an unresolved name fails loudly.

8. **Decided (2026-12-29):** every shape change to a released message gets a new version, an added optional field included. Several changes made together share one new version. While a pinned version is unreleased, the developer chooses to update it or to pin a new one.
9. **Decided (2026-12-29):** each handler gets its exact message type. Only an upcaster changes that, and it chooses whether the original type's handlers still fire, per handler if possible. A perspective only ever sees the final event of an upcast, never the original as well.
10. **Decided (2026-12-29):** strict is on by default, for existing applications too. Their first build fails until they pin once, which records every message as version 1.
11. **Decided (2026-12-29):** phases 1 to 6 ship in one PR. #3389 stays its own PR, because it fixes data loss that happens today.

## Message keys, pinned contracts and reasons (2026-12-29)

- **Keys:** `[SchemaVersion("Domain.Events.CartCreated", 2)]` or `[SchemaVersion(typeof(CartCreated), 2)]` makes a differently named class a version of a message. A plain name works too: `[SchemaVersion("my-message", 1)]`. Without one, the key is the type's full name when first pinned, frozen from then on. Two types claiming one key and version is a build error, or a startup error across assemblies.
- `[PinnedId]` still identifies each class; the key groups the versions of one message. `[RepresentsMessage]` stays for read-only types in other services.
- **Reason:** a property on `[SchemaVersion]` and `[InVersions]`. Required for anything after version 1 by default, blank text refused, relaxed by an MSBuild property, and copied into the pinned file.
- **Pinned files, proposed:** one committed file per message version, `.whizbang/contracts/<key>/v<n>.json`, holding the full nested shape and the reason. A released file never changes. The existing `pinned-type-ledger.json` stays as the index of pins, names and former names.
- The shape covers nested types, JSON names, enum members, derived types, required members, stream id, protected members and declared defaults (a changed default changes what old events replay as).
- **Writing:** only an explicit pin writes these files. An ordinary build stops adding to the ledger.
- **Two ways to pin, both required (decided 2026-12-29):** the build option `dotnet build -p:WhizbangPin=new|update`, which comes with the generators package and needs no install, and the CLI, `whizbang contracts pin [--new|--update]`, with `status` and `verify`. The CLI runs the same build step, so both write identical files, and a test holds that. With neither flag the CLI asks when an unreleased version could be updated; without a terminal it fails and names the two flags. Build errors print both commands.
- **Released** means the file is on the shared branch. A CI check compares with that branch and refuses a changed or removed released file.
- **Replay proof:** a committed sample of each event version, with a test that reads it through to the current one.
- **Upcasters run only on event store reads today**, so a receptor handling a received message never sees the upcast event, and the live drain does not widen to an upcaster's source types. Decision 9 needs both covered. Prove each with a failing test first.
- **Startup or build error:** a perspective that applies only an event type an upcaster replaces, because it would silently receive nothing.
- **Between services:** a service built before a new version existed can't have its type or an upcaster for it. It reads the message as the newest version of that key it has, when compatible; otherwise phase 5's rules apply.

## Phase 0 findings (2026-12-28)

Two processes, each built against its own build of one contracts assembly (`tests/Whizbang.IndependentDeploy.Fixtures`), reading deliveries as the Service Bus and RabbitMQ transports do. `IndependentDeployTests` (`tests/Whizbang.Core.Integration.Tests/Versioning`) holds every result below that was run; its known-gap cases name the issue that will change each one.

- **The assembly version blocks nothing.** Unchanged messages cross between a 1.0.0 and a 2.0.0 build both ways.
- **An older reader strips new fields from what it stores (fixed by #3389).** Both transports hand over a typed envelope, and the consumer worker writes the inbox row from it, so every field the reader does not know is gone from the stored copy. The multi-service harness hides this, because its wire always delivers raw JSON.
- **Handled, but with data silently missing:** a renamed field (top level or nested), a required field the sender does not have (null in a non-nullable member), an enum member the reader does not have.
- **Refused and dead-lettered:** a changed field type, a decimal sent to a whole number, a derived type the reader does not have.
- **Discarded, and stored without its body:** a message type the reader does not have, and a renamed message in both directions, even with a pin and a committed former name. The discard was run here; that the database keeps no body for it is held by `InboxDiscardedOnReceiveKeepsNoBodySqlTests`.
- A derived type is written under its class name, not the name its `[JsonDerivedType]` declares, so renaming the class changes the wire.
- Which instance serves is decided per service database, so one service's version does not stop another's deploy (read in the code, not run).

## Handoff
- Read first: `proposals/type-definition-fingerprint.md` and `event-upcasting.md` in the docs repo, `docs/design/event-upcasting.md`, issue #2837.
- Coordinate with the AOT session (generated JSON code) and the integrity session (digests, redelivery) before phases 1 and 4.
- First step: open one issue per phase, so this can't be lost again.
- Not included: database outage handling (#2988).
