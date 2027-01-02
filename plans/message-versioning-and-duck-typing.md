# Plan: message versioning and duck typing

Examples of every approach: [message-contract-versioning-examples.md](message-contract-versioning-examples.md).

**Status:** phase 0 done 2026-12-28 (findings below); 1a (#3389, PR #3390) merged 2026-12-30; phase 1 in progress since 2026-12-29 on `feat/message-versioning` (rename faults first, then the shared resolver); phase 2 started 2026-12-31 (what is left waits for the message key decision); phases 3 and 4 in progress since 2026-12-31; 5 started 2026-12-31; 6 not started. Issues: #3370 (phase 0), #3389 (1a), #3371, #3372, #3373, #3374, #3375, #3376 (phase 6); #2837 is answered by phase 4.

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
Done 2026-12-29: `StoredTypeResolver`, held by WHIZ617, which fails the library's build when the JSON registry's name lookups are used anywhere else. The first three below go through it. It takes names only; the message key and version join it in phase 2, with their first failing test. The `$type` of a composite's children (`CompositeInboxFanout`) and typed `ReadAsync<T>` were done by 2026-12-31. Left: SQLite.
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
6. **Docs and proof:** the docs PR for this work, each page written as its feature turns green, each design rule linked to its test:
   - New: message contract locking; message contract versions; migrating a message contract (what works between services on different versions, per kind of change); reading a message as a local type.
   - Update: event upcasting; the pinned-type ledger (first: it says events stored under a former name still read, which was not true); the error reference.
   - Mark superseded: the schema evolution proposal.
   - Also mixed-version rolling deploy tests, and before/after timings on the claim, inbox and in-memory paths, with no extra writes.

## Decisions for Phil
1. **Decided (2026-12-28):** all phases, duck typing included, are in 1.0.
2. **Decided (2026-12-28):** senders don't have to opt in, because the reader names the exact message. A sender can opt out.
3. **Replaced by decision 8 (2026-12-29).** Was: only breaking changes need a version bump. A compatible change, such as an added optional field, gets a new hash and definition under the same version.
4. **Decided (2026-12-28):** a reader that has never seen a shape checks required fields on the first message per hash. Phase 5 adds services publishing their shapes ahead of time. In-memory mediation must not be affected (design point 12).

5. **Decided (2026-12-28):** the stripped fields are fixed on their own, before phase 1 (#3389).
6. **Decided (2026-12-28):** a message without a required field is refused only when it is read as a duck type. For a real type, adding a required field is a breaking change that needs a version bump and a converter, so stored events never start failing on replay.
7. **Decided (2026-12-28):** phase 1 starts with these changes, once the sessions it overlaps with have been asked. They have: the RabbitMQ receive path waits for #3347; `NormalizeTypeName`'s output must not change (digests compare per type name, and SQL has the same rule); new migrations are numbered above 1835; names resolve only through generated, registered tables, and an unresolved name fails loudly.

8. **Decided (2026-12-29):** every shape change to a released message gets a new version, an added optional field included. Several changes made together share one new version. While a locked version is unreleased, the developer chooses to update it or to lock a new one.
9. **Decided (2026-12-29):** each handler gets its exact message type. Only an upcaster changes that, and it chooses whether the original type's handlers still fire, per handler if possible. A perspective only ever sees the final event of an upcast, never the original as well.
10. **Decided (2026-12-29):** strict is on by default, for existing applications too. Their first build fails until they lock once, which records every message as version 1.
11. **Decided (2026-12-29):** phases 1 to 6 ship in one PR. #3389 stays its own PR, because it fixes data loss that happens today.
12. **Decided (2026-12-29):** the rename faults found while building phase 1 are fixed in this PR, not in ones of their own.
   - Fixed: event store reads and rebuilds skipped events stored under a former name.
   - Proven on both Postgres drivers, fix written: startup registered only an event's current name for each perspective. It removed the former name's association as an orphan and deleted the work still pending under it. `RenamedTypeAssociations` now registers each event under every name the catalog records, except a name that is another living type's now, and the associations hash covers them. An association whose handler was really removed is still cleaned up, and an application that renamed nothing registers what it did before.
   - Proven for the database step only: an event stored in the inbox under a former name is stored as sent and queued for the same perspectives.
   - Fixed: the receive gate discarded a message under a former name before it reached the inbox, and the startup cleanup deleted one already waiting there. `WhizbangReceptorRegistryQueryAdapter` now answers for the type the name became. The phase 0 case for an older sender passes.
   - Fixed: a consumed event's former namespace is subscribed, and addressed delivery advertises former names.
   - Fixed 2026-12-31, red then green: a typed event read (`ReadAsync<T>`, `GetEventsBetweenAsync<T>`) returned every event of the stream as `T`; it now returns `T`'s own events, under any name `T` has had, as the in-memory store and the archive half already did. A read typed as an interface is not narrowed.
   - Fixed 2026-12-31: a renamed **command** keeps its former inbox subscribed. This covers an old sender and a new handler. An old handler and a new sender is not covered: the handler deploys before its senders (docs).
   - Fixed 2026-12-31: this service's own event sent back under its former name is still its own (`ReceiveConsumerGate.IsKnownEvent`).
   - Fixed 2026-12-31: integrity's consumed types list a renamed event under every name, so its open repairs are kept and its older events audited. The subscription-expansion worker carries a rename's registration over, backfills a former name never asked for, and asks once more for one an earlier release dropped.
   - Integrity, from the integrity session's review of 2026-12-31, all in this PR:
     - A rename that moves the **namespace**: ownership is judged by the current name, then by the stored one, each name judged whole (`IntegrityDomainOwnership`, `MisattributedOrigin`, `OwnedNamespaceMatcher.IsLocalEventType`).
     - `ConvergenceRenamedEventTests`: one former-name event missing above the seal and one below, for a rename in place and one to another namespace.
     - A checkpoint rides the topic of a renamed event's type; its buckets keep the stored name.
   - `RenamedMessageDeliveryTests`: a command and an event sent under their former names to their former addresses reach the renamed consumer through a real RabbitMQ broker.
   - Proven 2026-12-31 at `1e4625002`: 2,462 integrity and convergence tests on Postgres pass, with 105 RabbitMQ, 105 component, 290 messaging and 54 independent-deploy tests. With the fixes taken out, the convergence pair (both renames), the consumed-type requeue, the RabbitMQ pair and the checkpoint topic each fail.
   - Integrity, later:
     - Later, not a condition of this PR: the rule fingerprint carries a former name with its current type's rules (a living type's own rules win; decide for a name also in `RetiredEventTypes`).
   - Open until the message carries its pin or key (phases 2 and 5): a new name sent to a build from before the rename.
   - Fixed: a Dapper replay threw on an event stored under a former name, so none of its stream could be read.
   - Kept on exact names: legacy child ids and integrity digests, which depend on the stored name.
   - Not a rename fault: the SQLite event store, which its code describes as for testing only. Its polymorphic read looks for the envelope's old long field names, so it skips every event the store writes today; `DapperSqliteEventStorePolymorphicTests` documents that. It also stores no type name, so versions and former names can't be resolved there. Undecided: fix it with the shared resolver, or have it refuse polymorphic reads instead of returning nothing. Recommended: refuse. Fixing it means storing the type and then carrying versions and upcasters on SQLite in every later phase.

## Message keys, contract locks and reasons (2026-12-29)

- **Terms (decided 2026-12-29):** a *contract version* is one version of a message; its *contract lock* is the committed file recording its shape and reason; an *upcaster* turns an older version into a newer one; a *contract migration* is all of it together, and is a word for the docs, not a command. A version is unlocked, locked (can still be updated) or released (never changes). **Documentation always uses the long form:** "message contract locking", "message contract lock", "message contract version", on every mention, not only the first. The short form is only for command, property and folder names, and for this plan. `[PinnedId]` and `whizbang schema pin` keep their names.
- **Keys:** `[SchemaVersion("Domain.Events.CartCreated", 2)]` or `[SchemaVersion(typeof(CartCreated), 2)]` makes a differently named class a version of a message. A plain name works too: `[SchemaVersion("my-message", 1)]`. Without one, the key is the type's full name when first locked, frozen from then on. Two types claiming one key and version is a build error, or a startup error across assemblies.
- `[PinnedId]` still identifies each class; the key groups the versions of one message. `[RepresentsMessage]` stays for read-only types in other services.
- **Reason:** a property on `[SchemaVersion]` and `[InVersions]`. Required for anything after version 1 by default, blank text refused, relaxed by an MSBuild property, and copied into the lock.
- **Contract locks:** one committed file per message version, `.whizbang/contracts/<key>/v<n>.json`, holding the full nested shape and the reason. A released file never changes. The existing `pinned-type-ledger.json` stays as the index of pins, names and former names.
- The shape covers nested types, JSON names, enum members, derived types, required members, stream id, protected members and declared defaults (a changed default changes what old events replay as). It also covers each derived type's `$type` value. That value is the simple name, and `_assignPolymorphicDiscriminators` turns it into the full name as soon as a second derived type of the same base shares the simple name, so adding a type can make stored payloads of another one unreadable. The generated base throws on a value it doesn't know. The lock must refuse that change, and a test must prove it.
- **Writing:** only an explicit lock writes these files. An ordinary build stops adding to the ledger.
- **Two ways to lock, both required (decided 2026-12-29):** the build option `dotnet build -p:WhizbangLockContracts=new|update`, which comes with the generators package and needs no install, and the CLI, `whizbang contracts lock [--new|--update]`, with `status` and `verify`. The CLI runs the same build step, so both write identical files, and a test holds that. With neither flag the CLI asks when an unreleased version could be updated; without a terminal it fails and names the two flags. Build errors print both commands.
- **Released** means the file is on the shared branch. A CI check compares with that branch and refuses a changed or removed released file.
- **Replay proof:** a committed sample of each event version, with a test that reads it through to the current one.
- **Done 2026-12-31.** Upcasters ran only on event store reads, so a receptor handling a received message never sees the upcast event, and the live drain does not widen to an upcaster's source types. Decision 9 needs both covered. Prove each with a failing test first.
- **Startup or build error:** a perspective that applies only an event type an upcaster replaces, because it would silently receive nothing.
- **Between services:** a service built before a new version existed can't have its type or an upcaster for it. It reads the message as the newest version of that key it has, when compatible; otherwise phase 5's rules apply.

### In-memory baseline (2026-12-31)
`DispatcherBenchmarks` and `VoidReceptorBenchmarks`, develop `6f49c957f` against `1e4625002` (phase 1), three alternating rounds in process on build-server-01.
- **Allocations are the same in all 17 benchmarks**, to within the 0.02 KB they vary by from round to round on develop too. Per call: local invoke 4.31 KB, send 3.10 KB, void receptor 1.01 KB, regular receptor 2.49 KB. For 100 commands: local invoke 436.1 KB, invoke many 429.7 KB, send 308.0 KB, send many 336.8 KB.
- **Timings are not a baseline.** The server's load was 37 to 65 and single rounds differ by more than two to one, in both directions. Repeat them on a quiet machine before the PR.

### Phase 2 progress
Built in slices, each committed red, then green.
- [x] `[SchemaVersion]` by version, name or type (`SchemaVersionAttributeTests`).
- [x] The full nested shape and its hash (`MessageContractShapeReader`, `MessageContractShapeReaderTests`: A1, A4 to A7, A12). Nested types are numbered in the hash, not named, so renaming one is no change. Framework types are named and not opened. An initializer in another assembly isn't recorded, because an editor sees it and a command-line build doesn't.
- [x] The lock file (`MessageContractLock`, `MessageContractLockTests`: B7, C5, C6, C12, G3). It also records the type's name and pinned id at lock time, which finds the message again after a rename, and a hash that shows an edit by hand.
- [x] Derived types and their `$type` values in the shape. The generated JSON and the shape share one rule (`PolymorphicDiscriminators`, `PolymorphicBases`), and `ASecondVariantOfTheSameSimpleName_ChangesTheValueOfTheFirst_AndTheHashAsync` proves the trap is seen. A lock that describes a type nothing refers to is refused.
- [x] Keys: which message and version a type is (`MessageContractIdentity`: D1, D3 to D5, D7, D8, D10), and file names (`MessageContractPaths`: C13). A type is found again by its pinned id, then by its name or a former name while the lock has no pinned id.
- [x] Adoption (`ContractLockBuildTests`: G2, G3, G6). Build cost (G7), measured 2026-12-31 on a project of 500 events with a nested record each, five alternating clean builds: 2.89 to 3.09 s with the check off, 2.97 to 3.15 s with it on. The analyzer itself takes 0.1 s, the JSON context generator 0.34 s.
- [x] `typeof` a type another assembly renamed: that assembly carries the key in its metadata (`MessageContractKeyGenerator`, from the ledger and the locks alone).
- [x] Random histories (`MessageContractRandomHistoryTests`): 12 numbered histories of 40 steps against a model written apart from the code. The build passes exactly when every version's lock says what the model says, and a released lock never changes. Proven by breaking the check: 6 of the 12 fail. They found that the reason of a removal replaced the reason of the version that added the field. Now a reason is about the latest version its attribute makes, and a lock keeps the reason it has when the code gives none of its own. Branches and merges are in `ReleasedContractsTests`; reading every stored event joins them in phase 5.
- [x] Decided against: an ordinary build that stops adding to the pinned-type ledger. The ledger also guards perspectives and strong ids, which no contract lock covers, and without the automatic entry a rename of a new one would go unseen. Ordinary builds still never write a contract lock (G5).
- [ ] G8, a native AOT host: nothing of contract locking runs in the application yet, so it is proven with the first part that does.
- [x] The build check (`MessageContractAnalyzer` over `MessageContractCheck`, `DeclaredContractReader`, `MessageContractLockSet`): WHIZ210 to WHIZ221, one id per problem (A1 to A3, A7 to A11, C4, C5, D1, D3 to D5, D8 to D10, G1). Settings: `WhizbangContractLocks=false` leaves a project out, `WhizbangRequireContractReason=false` drops only the reason rule. When a lock file can't be used, that is the only error, because nothing else can be trusted then.
- [x] The shipped packages lock their own messages: `Whizbang.Core` (79) and `Whizbang.Sagas` (13), the only two that declare any. The trimmed generator build they load (`Whizbang.Generators.FrameworkPackage`) carries the check. Tests and samples stay out, by `Directory.Build.props`. Locking them first showed that an empty collection was recorded as written, so `new()` to `[]` looked like a change; defaults are now recorded by what they are (`MemberDefaults`).
- [x] CI: `Gate · Message contracts` (`Test-MessageContracts.ps1`) runs `whizbang contracts verify --no-build` when a lock of the base was changed or removed, and is one of the jobs the merge gate waits for. The build check itself runs in every build. A shallow clone is refused only when it ends inside what is compared.
- [ ] In phase 6: the `<docs>` tags of this work point at pages not written yet (message-contract-versions, message-contract-locking, cli-contracts, whiz210 to whiz229), which `Test-DocsTagTarget.ps1` refuses until the docs PR has them.
- [ ] Open: a way to delete an event on purpose. WHIZ221 refuses it today, whatever its history; D9 allows it when a converter or the locked shape can still read what is stored. A deleted command is not reported.
- [x] `[InVersions]` on fields, the build half (`MemberVersions`, `FieldVersionCheck`, `MessageContractFieldVersionTests`: A8 to A10, D2, D6): one class describes each version from its own first to the highest its members make, and every one of them has to match its lock. WHIZ226 to WHIZ229: a member missing from some version that can't be read without, versions that can't be right, one name for two members in a version, and the attribute outside a message. Decided while building:
  - A version counts only when something makes it. One the members only pass over is a lock to match, another class's version, or a version skipped.
  - A member with former names only is there from the first of them on, and has its own name wherever none is given.
  - A member of an abstract base type versions every message that derives from it.
  - One reason is enough for a version, however many members make it.
- [x] `[InVersions]` at run time: reading an older version under the names it had is done in phase 5 (below); writing both names is still to do there.
- [x] Locking, the build option: `dotnet build -p:WhizbangLockContracts=new|update` (`MessageContractLockPlan`, `ContractLockBuildTests` on real projects in real Git repositories: A8, B1 to B6, B8, B9, G1, G4, G5). The analyzer works out the files and reports each as a WHIZ223; the compiler's log carries them to `SoftwareExtravaganza.Whizbang.Generators.ContractLocks.targets`, which writes all of them or none. Released means on the shared branch: `WhizbangSharedBranch`, or the remote's default branch, or its develop, main or master. An update of a released version is WHIZ224; not being able to tell, or to write, is WHIZ225. With no remote there is nobody a version was released to.
- [x] Locking, the CLI over the same build: `whizbang contracts lock [--new|--update]` and `status` (`ContractsCommandTests`, `ContractLockCliTests`: B5, B7). It asks only when a message changed under a version already locked, because otherwise nothing could be updated. Also proven: a message another generator wrote is checked and locked, and a project for two frameworks locks each message once and refuses one whose shape differs between them.
- [x] `whizbang contracts verify`: the CI check (`ReleasedContractsTests` on real repositories, `ContractsCommandTests`, `ContractLockCliTests`: C1 to C3, C5 to C12). It runs the build check, and compares every lock file of the repository with the shared branch: with where this branch began, with its tip, on the shared branch itself with the commit before, and with `--since` for a forced push. It fails when it can't tell. Two refinements of the matrix: a detached HEAD is fine as long as the history is there, because CI checks out commits; and a released lock that moved unchanged is not a loss, because a message that moves to another project takes its lock along (D1).
- [ ] Windows writing the same bytes as Linux and macOS (B7) is held by the fixed layout and `\n`; no Windows run has shown it yet.
- [ ] **Locks ship with the library (owner, 2026-12-31).** A packed contracts library carries its lock files, and its package's targets hand them to the consumer's build as `AdditionalFiles`; a project reference does the same from the project's folder. A generator can read those, and can't read a resource embedded in a referenced assembly. It gives a consumer the history of every message, deleted ones included: stand-ins are checked with no copy to keep, and `restore` works for a type that came from a package. They must not be taken for the consumer's own locks, nor reported as missing types there.
- [ ] On the wire (decided 2026-12-31; reviewed by the aot and integrity sessions):
  - One optional envelope member, `"cv": { "k": key, "v": version }` (`ct` is a hop's causation type and a sealed value's ciphertext). `k` is left out when it is the payload's type name. A message at version 1 named after its type carries nothing, and stays byte for byte what it is. No hash: a released version's shape is locked and the build and CI hold that (WHIZ211, `Gate · Message contracts`), so the version identifies it.
  - **Missing means unknown, never version 1.** A receiver on an older library stores a version 2 message without the member, and nothing repairs that: digests cover ids only and redelivery skips an event that is there. So a reader without a version does what it does today (every former name, the first type that can hold it), a version only ever narrows that, and a converter that needs the version doesn't run on an event without one unless it recognizes the shape itself.
  - [x] The generated table (`MessageContracts`): each type above version 1, or with a key of its own, registers both; a renamed message registers the key its lock has, and a type whose class is gone is never named in code.
  - [x] Stamped only when an envelope is serialized, from the table. Nothing in memory looks it up, and the envelope doesn't grow: three rarely set overrides moved into one lazily created object. **The stamp describes the payload beside it:** one serialized here has this service's version, one kept as its sender wrote it has the sender's, or none (`EnvelopeContractWireTests`).
  - The version has to be known before the payload is read, in whatever order the members come: PostgreSQL sorts `jsonb` keys by length, so `p` comes first there. The member itself is read in any order; what reads a payload by it (below) has to look first.
  - The stored payload stays in the shape the version names. A path that stores a converted payload changes the version with it. A service that forwards a message it didn't write keeps both.
  - [x] Kept in stored metadata, no column: `EnvelopeMetadata.Contract` and every writer and reader. `EnvelopeContractGuardTests` finds each place in `src` that builds an envelope and fails for one that neither carries the member nor is listed as making a new message. It reads C# only: the two SQL emit chains, which store nearly every event, left the version out until migration 2001 (2027-01-01), held by `StoredContractVersionSqlTests`.
  - [x] Children: `RedeliveryComposite`, `CoalescedEventsComposite` and `AuditEventsComposite` carry `InnerContracts` beside their other lists, only when a child has something to say. An ordinary composite's stamp holds its children's (`"i"`). A child never inherits its composite's own version.
  - [x] The nested type is registered in the framework's own JSON context, and a reader passes over members it doesn't know in it.
  - What reads it: the converter that applies, and the stand-in made for the version. Not yet a message whose name is unknown here but whose key is not: reading it would fire handlers while its rows match no association, so read models would miss it. That belongs to phase 5's messages that wait for a reader.

### Phase 3 progress
Built like phase 2: each slice red, then green. ADO 22663 and the card are in progress since 2026-12-31. Until a message carries its version and hash (phase 2's open part), a message is matched by its name, and its own fields decide which local type can read it.
- [x] `[RepresentsMessage("Ns.Message", Version = n)]`, and its build errors (`RepresentsMessageAnalyzer`, WHIZ230 to WHIZ232): used where it can't work, two types for one message and version, and a type that is never read because the real one is here. A type that represents a message is not a message of this project: it gets no contract and no lock.
- [x] The compatibility rules (`ContractCompatibility`), checked at build time against the sender's lock when it is at hand (WHIZ233): a copy in `.whizbang/represented/<message>/v<n>.json`, or the sender's own file named with a `WhizbangRepresentedContracts` item. A number may be read as a wider one, a list as a set, a guid as a strong id; an enum or a base type has to know everything that can be sent; protection and the stream id have to be the same. Without the lock the build says nothing, because it knows nothing.
- [x] Generated registration of each representation (`MessageRepresentationGenerator`, `MessageRepresentations`), with the members it requires, and a startup error when two assemblies represent one message and version (`MessageRepresentationsValidator`, on every host). A message whose sender gave it a name of its own (`[SchemaVersion("cart", 1)]`) is found by its type name only until the key is on the wire.
- [x] Reading a stored payload (`RepresentedMessageReader`, asked by both deserializers only when no real type is registered): the newest type that can hold the message, which means its required members are there and every value fits. The envelope of such a message is received with its payload left as raw JSON, so the sender's fields are never dropped. A stand-in is not a name of the message: `TryResolve`, `TryGetCurrentName` and every writer still find nothing.
- [x] Reading events from the event store, on both Postgres drivers (`TryResolveReadType`, the payload-aware `IsReadAs`; `EventStoreRepresentedReadTests`, `DapperEventStoreRepresentedReadTests`). Which local type reads an event is one answer for the service: a reader that handles only another one skips it, and an event none can hold fails the read of whoever asked for it. `TryResolveType` still doesn't know stand-ins, because audit, tags, retention and integrity ask what an event is, not how to read it. The keys of protected members are not fetched ahead for a represented event (`AcquireForStreamEventsAsync`), so its read waits for them; that is slower and not wrong.
- [x] A refusal (`MessageRepresentationRefusedException`) says what each type is missing, is counted (`whizbang.messages.representation_refused`), and dead-letters the message as this build's gap, so a later build replays it. Before that was added the dispatch worker would have completed the message, and lost it.
- [x] A value its sender sealed is refused for a member the local type doesn't protect, even when the member could hold it, so ciphertext never passes for data.
- [ ] Waiting for the version and hash on the wire: checking once per hash, choosing by version, and a sender that opts out.

Decided while planning: `Version` left out means any version no other type claims. Meaning version 1 would stop a reader the day its sender made version 2, although it can still read it.

### Phase 4 progress
Same way of working. ADO 22664 and the card are in progress since 2026-12-31.
- [x] The receive gate (`WhizbangReceptorRegistryQueryAdapter`, `ReceiveConsumerGate.IsHandledEvent`, `ReceivedInboxMessageBuilder`): a message is consumed here when a local type that represents it is, and it is an event when that type is. Asked by name, before the payload is read, so one of several types being consumed is enough. The echo rule doesn't count stand-ins: a service with no type for an event never wrote it.
- [x] `[RepresentsMessage]` takes the name as it is sent, `Namespace.Type, Assembly`, and the build refuses one without the assembly (WHIZ230). Topics, adverts, backfill and stored events are all matched by the whole name, so SQL keeps its exact match and needs no migration. A sender's locks are found by the type name they record, so a message with a name of its own works too, and none of this waits for the message key.
- [x] Subscriptions, command inboxes, the advertised set, the consumed set, backfill of a new consumption, and the associations and their hash on both drivers: all ask `RenamedTypeAssociations.From`, which lists what a type represents beside its former names. Swapping a shared type for a local one is the same consumption and backfills nothing.
- [x] A represented event in a namespace the service owns is refused when it starts, unless the namespace is absorbed: it would never be subscribed, and nothing would say so.
- [x] The drain (`PerspectiveWorker._failUnreadableDrainRowsAsync`): the database queues a message for every perspective that applies a type standing for it, and one type reads it. A row another local type reads is completed without applying; a refused one fails as this build's gap (`SerializerRegistrationMissing`), so a later build gets it back. The stores throw a refusal instead of leaving the row out, so the drain can tell the two apart; it then reads row by row, as it did for any read that throws.
- [x] The history check before a stream's first event (`ArchivedStreamHistorySql.AnyHandledOrArchived`) and the wait for a collective's predecessor count represented events. `PendingStreamEvents` needs nothing: it holds only what this service is about to store, which always has a type here.
- [x] Tag hooks (`HookedTagTypes`): a hook on a tag of a local type keeps the message it represents.
- [x] A represented event inside a composite (`CompositeInboxFanout`) is stored as it was sent, under the id every consumer gives it. A refused one refuses the whole composite, which is dead-lettered with the reason a later build gets it back for. A child names no assembly, so a message represented under two assemblies takes the first declared.
- [x] A rebuild replays a stream that only holds represented events (`PerspectiveRebuilder._effectiveEventTypes`). A rewind already starts from one, because its rule (migration 660) asks the associations, which name the sender's event.
- [x] Converted events (#2837), way B, 2026-12-31. What a converter reads is one more name of each type it makes, so associations on both drivers (and their hash), subscriptions, the receive gate, consumed lists and the rebuild all include it, through as many steps as it takes. The drain and the checkpoint read widen like a replay. A row with nothing to apply (the converter declined the event, or made something its perspective doesn't read) is completed, except when its cursor waits for a rewind, which is found by that row; an event that couldn't be read is still failed, told apart by reading it once more. Live, rewound and rebuilt give one row, beside the same history unconverted (`PerspectiveRewindLoopTests.ConvertedEvents`).
- [x] Received messages (E7 to E11): converted where every stage's message is read, before any handler. `AlsoDeliverOriginalTo` chooses the original's handlers, which join the same run with the original message. Commands through `ICommandUpcaster`. A perspective that applies only a replaced type stops the start (E8, `ReplacedEventValidator`).
- [ ] A rewind over only declined events settles: needs #3464.
- [ ] Left from the review of way B: **Decided 2026-12-31: way B.** Reviewed with the integrity session; nothing is written yet.
  - **Way A, planned so far: an association kind for replay only.** Live processing ignores it. Its rules, from the review: count both kinds in `wh_rewind_reap_floor`, `wh_origin_position_fill_readers`, the replay branch of `_wh_origin_marks_of`, `wh_replay_order_catch_up_events`, the straggler confirmation inside `_wh_emit_received_events` (not its queueing), `StreamPrefixTruncateSql.ConsumingPerspectiveNamesAsync` and the ephemeral reap gate (three places together, only where the perspective has a cursor); not in the queueing, `wh_prefix_cut_snapshots` or `_wh_hand_on_cursors`. Decide what removing an upcaster does to queued triggers and flagged cursors. Known cost: a converted event that arrives after the upgrade is not applied until something rewinds or rebuilds, so live and rebuild differ.
  - **Way B, recommended: queue converted types like any other a perspective reads,** as ordinary associations. Every rule above then holds as it is, with no new kind and no migration, and live equals rebuild. It matches the decision that a perspective only sees the final event. A converter that declines an event, or yields a type the perspective doesn't read, completes the row without applying, as the drain now does for an event another local type reads. The drain's read has to widen to the converter's sources, as `ReadPolymorphicAsync` does. It changes live behavior for services that already have a type-changing converter.
  - Either way, test: the association says a type may be read, and the converter can decline, so a replay that applies nothing must settle and not loop (agree with #3464's `wh_settle_empty_rewind`); an older instance re-registering in a rolling deploy; adding only a converter changes the associations hash on both drivers (EF's is a compile-time constant). Migration numbers 1840 to 1882 are taken; 1890 and up was free.

### Decisions of 2026-12-31 (afternoon)
1. **The message key and version travel with each message: yes.** This opens the rest of phase 2 and most of phase 5. (A reused former name can't be rescued by it after all: see phase 5.)
2. **SQLite refuses a read that asks for several event types,** with a clear error, until it stores the type.
3. **Done 2027-01-01 (`contracts remove`, `contracts restore`, `removed.json`, WHIZ236).** **Deleting an event type (approved 2026-12-31): the C# goes, the locked definition stays.** `whizbang contracts remove <event> --reason "..."` records the removal, after which the build accepts the missing class (WHIZ221 otherwise). `whizbang contracts restore <event> [--version n]` writes the C# back from the lock, also for a type that came from a package. A source generator can't bring the type back for Whizbang's own generators, because generators don't see each other's output, so restoring writes a file. A lock holds what a reader of the JSON depends on; before release it also has to record behavior attributes (superseding, ephemeral, tags) and the C# name of a member whose JSON name differs. "Retire" is taken: `RetiredEventTypesOptions` purges stored events.
4. **Converted events are queued for read models like any other (#2837, way B).**
5. **A rename inside a type a message carries needs a new version of every message that carries it,** like any change. The build already asks for it (A4); what is left is reading the old value: the former name is marked on the carried type, and the message's version says when it applies.

### Phase 5 progress
Same way of working. ADO 22665 and the card are in progress since 2026-12-31. What needs the message key waits for that decision.
- [x] A renamed member is read from an older message under each name it had (`[InVersions(Through = n, Name = "Old")]`): the generated reader takes the former names itself, for positional records, initializers, `required` members and JSON names of their own (`FormerMemberNameReadTests`). Its own name wins or, for a member set after construction, whichever comes last; Whizbang only ever writes both with one value. Nothing changes for a type without a renamed member, and a former name is never written.
- [x] What reads a payload by name without reading the message knows the former names too, from one generated table (`FormerMemberNames`): the superseding key, the subjects of protected members, and the members a stand-in requires.
- [x] A former name nothing can read into (no setter, a struct, an init accessor in a generic type) is refused by the build (WHIZ234).
- [x] **A name belongs to one member for as long as the message exists (2026-12-31).** Phase 2 allowed reusing a freed name. The version on the message can't rescue that: a message at version 1 says nothing of its version, so nothing tells whose an old value is, and it would land in the other member. WHIZ228 now refuses it, across versions and without regard to case, for messages and for stand-ins.
- [x] A rename inside a type a message carries (2027-01-01): `[FormerName("Street")]` on the member, read wherever the type is carried, in lists too. A carried type has no versions, so it gives the name alone, and every message carrying it needs a new version as for any change. The lock records the name (`formerly`), so taking the mark off later is a change as well. The build error for a rename without the mark says to add it; WHIZ235 refuses a blank name, its own, another member's, or the mark on a message's own member.
- [ ] Design for the rest (2027-01-01). Old to new is done by the attributes, the converters and the former names. New to old needs the four below. `IndependentDeployTests` is the judge: its later build gets the attributes a developer is told to use, and each known gap is then either gone or listed here as a limit.
  1. **Old names are still written.** A renamed member is written under its former names too, for as long as some running service reads a version that had them, and always while that isn't known. The value is the same, so a reader that takes either is right. A carried type's `[FormerName]` has no version, so it is written while any reader of any message that carries it is behind. Nothing is added to a type without a rename, and nothing in memory.
  2. **Services say what they read.** The set a service already advertises to senders (`AddressedKeepSet`) gains the version it reads of each message, where that is above 1. A sender compares them with its own versions when a set changes, not per message, and holds one flag per renamed member. A service on an older library advertises none, which counts as behind.
  3. **A renamed message is known by its key.** The key travels as `cv.k` whenever the name differs from it. A reader with no type of that name, but one for the key, reads it as that one: the gate keeps it, its handlers run, and the perspectives that apply that type are associated with the new name, written once when a name is first seen and not per message. The stored name stays the sender's.
  4. **What can't be read waits for a build that can.** The place for it exists: `SerializerRegistrationMissing` is held, logged and counted, and replayed once after a deploy (migration 1540). A message whose version is above the one this build has, and whose payload it refuses, is filed there and not as malformed. This uses the dead-letter table as the waiting room; "never dead-lettered" in design point 10 then means never given up on.
  - **From the aot review (2027-01-01).** For 1: `JsonPropertyInfo.ShouldSerialize` in the generated metadata (System.Text.Json ignores a `ShouldSerializeX` method), and no type with a former name may take a path that writes members without asking it; a test writes through each path with the flag on and off and compares the bytes. The flag sits behind a holder a test can scope, because two hosts can share a process. The new name is always written and only the old ones vary. When both names arrive with different values, a test pins which wins.
  - For 3: the pair is never put in `JsonContextRegistry`'s table, whose every change re-freezes it on the read path, which other callers take as generated and trusted, and which a sender could then fill at will. A separate lookup by name and key together, asked only after the table misses, resolved through `MessageContracts`, with a limit on its size. An unknown key still fails loudly, and a name known here that arrives with another type's key is refused.
  - **From the integrity review (2027-01-01).** Each needs a failing test first.
    - For 1, found while reading the generator: it emits metadata only (`SerializeHandler = null`), so nothing writes a member without asking `ShouldSerialize`. But a read model that holds a carried type is written by the same metadata, and its documents must never hold a former name: the options a document is stored with leave them out.
    - For 1: a protected or shreddable member is protected under its former names too, or erasure leaves a copy (E13). Pin that nothing hashes payload bytes.
    - For 2: the versions, where above 1, are part of `KeepSet.Fingerprint`, or a raised version never travels; a service without one keeps today's hash. A service's version is the **lowest** any live instance reads, and an instance that says nothing counts as 1, so a rolling deploy doesn't stop the old names while an old instance still receives. Absent means behind, also after `FitToCap` turned types into a namespace.
    - For 2, simpler than planned: a service lists what it reads as one more kept name for each message above version 1, `<key>@<version>`. The list's fingerprint, its exchange, its size limit, its storage and its union over the live instances then do the rest as they are: a raised version changes the hash, a set without one keeps today's, a rolling deploy lists both versions and a sender takes the lowest, and one left out for size is behind. No column and no new member. An instance on an older library can't list any, and only the database knows one is there: `wh_build_service_keep_set` (redefined in migration 2000) adds `<key>@1` for every listed version while a live instance registered below protocol level 2, so a service that adopts this release and changes a message in one deploy is not taken for upgraded too early.
    - For 3, addressing: a sender knows the former names of its own type, so it also addresses a service that lists one of those.
    - For 3: a learned name's association is marked as learned, in the database, and the function that registers associations never takes one for an orphan while its target still applies a type of that key: an older instance's call would otherwise delete it **and the work queued under it**. It is written in the transaction that stores the first event of that name, before the fan-out reads associations, and the straggler path runs once per learned name for what came earlier. Check first that an addressed sender sends a name the reader never listed when it knows the key, and that a learned name is audited with its origin.
    - For 4, decided after the review: **an event is stored as it was received, and only its application waits.** The digest then matches, the seal moves, the stream's order holds and repair has nothing to ask for. What waits: each perspective's row, and the handling by receptors, which is held beside it and run once when it can be. A command waits whole. The wait has a reason of its own, holds the version it needs, and ends when a build that reads that version starts, however many deploys that takes (1540 offers a message again once). No retention rule purges it, and a health signal and the docs say a read model is missing it meanwhile.
    - The convergence harness carries 3 and 4: a consumer one version behind, then upgraded, reaches a fixed point with no operator.
  - Migration numbers 1950 to 1967 are taken by #3481. Use 2000 and up.
  - **Point 3, how (2027-01-01, after reading the receive path).** A message under a name nobody here has already arrives untyped, with its contract, and `TransportConsumerWorker` then stores it settled as "no local consumer". So the name is learned just before that question is asked, and from then on it is one more former name of the type:
    - `LearnedMessageNames` (Core): `Learn(storedName, contract)` takes a name only when the name resolves to nothing, the contract names a key, and that key has a type here. It has a limit, it never touches `JsonContextRegistry`'s table, and a name already known is never learned again, whatever key it comes with.
    - Two places ask it, and everything else asks those: `StoredTypeResolver.TryResolve` after the generated table misses (reading, the gate, receptors, classification, ownership), and `RenamedTypeAssociations.From` (associations and their hash, the keep set, subscriptions, rebuilds).
    - A known name that arrives with the key of **another** type here is refused and held, never read as the type of that name. A known name with a key nobody here has is read as its name says: a later build may have given the message a key.
    - Kept in the database (`wh_learned_message_names`: name, key) and written in the transaction that stores the first message of that name, with its perspective associations, before the emit chain reads them. A start reads the table before it registers associations, so they are in what it registers. `register_message_associations` never takes an association of a learned name for an orphan: an older instance, which doesn't know the table, would delete it and the work queued under it.
    - Changed while building (2027-01-01): what a start registers does **not** name learned names, or two builds of a service would each find the other's hash changed. Their association rows are written when a name is kept, copied from the rows of the type's current name, and `register_message_associations` leaves a learned name's row alone while its type's own row for the same target is registered.
    - Kept per host, not per process: two hosts of one process share the learned table and not a database. Each keeps a name before it stores the first message under it.
    - An offloaded message says its real name only after its body is fetched, and a composite's children each say theirs (`cv.i`). Both are learned from there too.
    - A known name with another message's key goes to dead-letter custody on receipt, with its reason. Stored under that name, the event store would hand it to the wrong perspective.
    - Another live instance learns it from the same table when it meets the name, and a message of it that arrives there teaches it directly.
    - The sender also addresses a service that lists a former name of its type, or it never sends the message there at all.
    - A build that has the new name itself finds it in the generated table first, and the learned row then changes nothing.
  - Waiting (point 4) is done: `WrittenByALaterVersion` (37), `wh_release_readable_dead_letters` (2002). Events were already stored when claimed, before anything reads them, so only the reason and its release were missing. An unreadable perspective row that waits is held at its first failure.
  - A rewind over events a converter declined was held open without end, since the association rows name what the converter reads. The instance now says what it judged (2003).
  - A message no handler here wants is still discarded. When a later build wants it, the subscription backfill asks for its history, as for any event.
- [ ] The keep-serving decision between instances of one service uses contracts, with the application version as the fallback (`UpgradeOrder`).
  - Each instance records one hash of its contract locks at its start (migration 2005). An older instance serves beside a newer application version with the same hash and the same library version, as long as there is nothing in the schema to apply or roll back. It never changes the schema beside a newer one.
  - The hash comes from the locks, not from the message catalog: the catalog's shape hash looks one level deep. An assembly with messages and no locks has none, and then the version decides.
- Found with the two-build fixture (2027-01-01): a required member could not be retired, because WHIZ226 asks to take `required` off and WHIZ210 then reported version 1 as changed. A retired member now counts as it was locked.
- Checked (2027-01-01): nothing compares messages by a hash of their payload, so writing a member under two names is safe. The only hashes over payload bytes are `IntegrityDeliveryId`, of the library's own deliveries, and the claim of an offloaded body, which is checked against the stored bytes.
- **Limits, documented:**
  - An event moved to another namespace is published to another topic, which a service not deployed yet doesn't subscribe to. It gets the history once deployed.
  - A stand-in recognizes a renamed message only while the message's key is the name the stand-in declares.
  - A renamed event inside a coalesced bundle waits for the next deploy, because the bundle names it without its assembly.
  - A reader gets an enum value it has no member for without a word.
- [ ] The phase 0 test passes in both directions.

## Scenario matrix for contract locks (2026-12-29)

Every row is at least one test, red first, and names its test here once written. "Released" means on the shared branch. Git rows run against real temporary repositories, build rows against real projects, storage rows against real Postgres with rows written by an older build.

**A. Changing a message**
| # | Scenario | Expected |
|---|---|---|
| A1 | Released message: field added, removed, renamed, or retyped, with no version | Build error naming the field and both lock commands |
| A2 | Same change, attributed but not locked | A different error: lock needed |
| A3 | Attributed and locked | Builds |
| A4 | Change in a nested type, a base type, or a type from another assembly | Same as a direct change, for every message that uses it |
| A5 | JSON name, enum member, derived type, required, nullability, stream id, protected member or default value changed | Same as a field change |
| A6 | Members reordered, comments, formatting, methods or computed members changed | No change reported |
| A7 | Changed and then changed back before locking | No change reported |
| A8 | Several changes in several messages, one lock | One new version per changed message |
| A9 | Version skipped (1 to 3), repeated or lowered | Build error |
| A10 | Reason missing, blank or a placeholder | Build error when strict; off by setting |
| A11 | Same shape, new meaning, version raised by hand | Locks a new version |
| A12 | Recursive types, generics, records, structs, collections and dictionaries | Shape is finite and stable |

**B. Update or new**
| # | Scenario | Expected |
|---|---|---|
| B1 | Latest version unreleased, `update` | That file is rewritten |
| B2 | Latest version unreleased, `new` | The next version is added; the old file is untouched |
| B3 | Latest version released, `update` | Refused, naming `new`; nothing written |
| B4 | One lock covers a released and an unreleased message, `update` | Refused as a whole; nothing half written |
| B5 | Neither flag, no terminal | Fails and names both flags |
| B6 | Lock with nothing changed | No file touched, byte for byte |
| B7 | The same lock from the build and from the CLI, on Windows, macOS and Linux | Identical files |
| B8 | Lock stopped part way, disk full, or read-only file | Old files intact, clear error |
| B9 | Two locks at once, parallel project builds, several target frameworks | One consistent result |

**C. Git conflicts and rewrites**
| # | Scenario | Expected |
|---|---|---|
| C1 | Two branches change different messages | Merge cleanly; build passes |
| C2 | Two branches both add v3 of one message | Git conflict; the second locks v4 after merging |
| C3 | Both add v3 with the same content | Merges; build passes |
| C4 | A C2 conflict resolved by keeping one file but both code changes | Build error: code does not match the lock |
| C5 | Conflict markers left in a file, broken JSON, empty file | Build error naming the file, never treated as "no lock" |
| C6 | Rebase, squash merge, cherry-pick or amended history | Same verdict as before, since content is compared, not commits |
| C7 | A released file edited, deleted, renamed or moved | CI check fails |
| C8 | A released file and its code changed together so the build passes | CI check still fails |
| C9 | Shared branch force-pushed or a release reverted | CI check says which files disappeared; never passes silently |
| C10 | Shallow clone, missing shared branch, detached HEAD or not a Git repository | CI check fails and says why; it never passes for lack of data |
| C11 | Hotfix branch from an older release adds v3 while the main branch already has a v3 | Conflict on merge back, handled as C2 |
| C12 | Line endings or a formatter change a released file | Not a change; content is compared in canonical form |
| C13 | Two keys that differ only by case or by characters a file name can't hold | Distinct files on every operating system |

**D. Identity**
| # | Scenario | Expected |
|---|---|---|
| D1 | Class renamed or moved to another namespace or assembly | Key and history kept; no new version |
| D2 | Renamed and changed together | Both recorded, in one lock |
| D3 | String key and `typeof` for the same message | Same key |
| D4 | Two types claim one key and version, in one assembly or two | Build error, or startup error |
| D5 | A key changed on a released message, or `typeof` chains that form a loop | Build error |
| D6 | Field versions reach a version that another class also claims | Build error |
| D7 | A name swap: A renamed to B while B is renamed to A | Refused unless both are locked, then each keeps its own history |
| D8 | A new message reuses a deleted message's name | Build error |
| D9 | An event class deleted | Build error unless a converter or its locked shape can still read its history |
| D10 | `[PinnedId]` changed, copied onto a second type, or missing | Build error |

**E. Stored history and replay**
| # | Scenario | Expected |
|---|---|---|
| E1 | Every locked sample read through to the current version | Equals its approved result |
| E2 | v1 to v4 through each step; one step missing | Works; build or startup error |
| E3 | Converter loop, converter throws, or returns null | Startup error; the event is reported, never skipped |
| E4 | Rows from before versions existed | Read as they do today |
| E5 | Rows stored under a former name | Read, on every event store and every read path |
| E6 | Live, replay, rebuild, rewind, snapshot and archive restore of the same history | The same state |
| E7 | Perspective with an upcast event | Applied once, as the final event only |
| E8 | Perspective that applies only the replaced type | Startup or build error |
| E9 | Upcaster keeps, drops or picks per handler the original's handlers | Exactly the chosen handlers run, once each |
| E10 | A handler that takes both types | One run for each type it was chosen to receive |
| E11 | Retry, redelivery or a crash half way through an upcast message | No handler runs twice, no event is emitted twice |
| E12 | Upcast changes the stream id | Same rules as today's re-key |
| E13 | Protected or shredded members in an old version | Stay protected; erased stays erased |
| E14 | Digests, repair and redelivery between services on different versions | Agree; stored name and payload unchanged |
| E15 | A draft version changed after events were stored under it | Detected and reported by shape, not misread |

**F. Between services and during a deploy**
| # | Scenario | Expected |
|---|---|---|
| F1 | Old sender to new reader, new sender to old reader, every kind of change in A | Read, converted or held with an alert. Never lost, never silently missing data |
| F2 | Two instances of one service on different versions | Each message handled once |
| F3 | Deploy rolled back after new versions were stored | The old build reads them or holds them |
| F4 | Reader several versions behind | As F1 |
| F5 | F1 on Service Bus, RabbitMQ and in-memory delivery, for single, composite and offloaded messages | Same result on each |

**G. Adoption and tools**
| # | Scenario | Expected |
|---|---|---|
| G1 | Existing app upgrades with no locks | One error with the command; one lock records everything as v1 |
| G2 | Existing ledger with former names | Carried over; no history lost |
| G3 | Contract locks written by a newer library version | Clear error, no rewrite |
| G4 | Lock while the build has other errors | Those errors are shown; nothing is written |
| G5 | Ordinary build, CI build and editor build | Never write a lock |
| G6 | Clean checkout, and a second build with no change | Same verdict; nothing recompiles |
| G7 | Hundreds of messages | Build time measured against today's |
| G8 | Native AOT host | Same results as JIT |

Beyond the rows, a generated test makes random sequences of edits, locks, branches and merges, and holds three rules: a released file never changes, every stored event stays readable, and the build passes only when code and locks agree.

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
