# Test Projects Overview

Every test project declares its **type** in `<WhizbangTestType>` and its suite **tags** in
`<WhizbangTestTags>`. The type decides which runs select the project; the tags decide which
integration suite runs it. Both are load-bearing: a project whose type or tag no tool knows builds
fine and then never runs, with every check green. #1196 found 214 integration tests that had never run
in CI that way, and `Whizbang.LanguageServer.Tests` ran nowhere until #1264 because it declared no type.

## Test types

| Type | What a test in it may do | Naming | `Run-Tests.ps1` mode | CI suite |
|------|--------------------------|--------|----------------------|----------|
| **Unit** | One deterministic flow: an injected fake clock, no background threads or hosted workers, no real I/O. Nothing in it can race, so it cannot be timing-dependent. | `<Source>.Tests` | `Unit`, `AiUnit` | Test · Unit |
| **Component** | Real workers and threads in one process, no external infrastructure. The test fixes every interleaving through signals, and every asynchronous assertion waits on the signal for the exact transition it asserts: never a delay, a poll, a timeout used as a wait, or something that merely correlates (`StopAsync` returning, a completion report). | `<Source>.Component.Tests` | `Component`, `AiComponent` | Test · Component |
| **Integration** | Containers and real infrastructure. Each project carries the tag of the suite that runs it. | `<Source>.Integration.Tests` | `Integration`, `AiIntegrations` (with `-Tag`) | one per tag |
| **Benchmark** | BenchmarkDotNet measurements. | `Whizbang.Benchmarks*` | never | none (on demand) |
| **Soak** | Load, stress and soak measurements; wall-clock properties. | `Whizbang.Soak.Tests` | never | none (`scripts/Run-Soak.ps1`) |
| **NativeAot** | Integration tests published with `PublishAot` and run as a native executable: against a real PostgreSQL, or GraphQL in memory. | `Whizbang.NativeAot.Integration.Tests`, `Whizbang.NativeAot.GraphQL.Tests` | never | Test · Native AOT, Test · Native AOT GraphQL (`ci.yml`, each when the change reaches it) |

`-Mode All` and `-Mode Ai` run Unit, Component and Integration projects.

### Classifying a test

Take the first rule that matches (#1267). The types follow Michael Feathers' unit-test rules and
Google's small/medium/large test sizes; the `testing` skill (`.claude/skills/testing/SKILL.md`) has
the reasoning.

1. Containers, a database, a broker, the network or real cloud infrastructure: **Integration**.
2. Starts a child process: **Integration** (it crosses a process boundary).
3. Starts a hosted worker, `Task.Run` or a `Thread`: **Component**.
4. Reads or writes the real file system: **Component**.
5. Sleeps or reads the real clock, otherwise one flow: **stays Unit**, refactored onto an injected
   `TimeProvider` driven by `FakeTimeProvider`. Moving it would keep the race; only a class that
   cannot take a fake clock moves to Component, with the reason in its pull request.
6. Otherwise: **Unit**.

Tags follow the type: `Unit` for unit projects, `Component` for component projects, and for
integration projects the suite tag (`Postgres`, `RabbitMQ`, `AzureServiceBus`, `AzureBlob`,
`InMemory`, or the plain `Integration` for in-process hosts) plus `Docker` when it starts containers.

### Unit projects are unit-pure

The Unit projects predate the Component type and once held tests that started real workers, used the
real clock, or did real I/O. #1264 moved each one to the project its type calls for, and refactored the
tests that only slept or read the clock onto a fake clock instead (`.claude/skills/testing/SKILL.md`,
rule 5):

- the record is `plans/test-separation-inventory.md` (with `plans/test-separation-inventory.csv`): every
  test class in every Unit project, classified with the construct that would make it non-unit. Every
  Unit project now shows zero non-unit classes;
- the purity guard (`.github/scripts/Get-TestPurity.ps1`, run by "Test · Pipeline scripts") fails the
  build on any class in a Unit project that breaks this, naming the class and the construct.

## Running tests

```bash
pwsh scripts/Run-Tests.ps1 -Mode AiUnit          # unit tests only (fast)
pwsh scripts/Run-Tests.ps1 -Mode AiComponent     # component tests only
pwsh scripts/Run-Tests.ps1 -Mode AiIntegrations  # integration tests only (Docker)
pwsh scripts/Run-Tests.ps1 -Mode Ai              # Unit, Component and Integration
pwsh scripts/Run-Tests.ps1 -ProjectFilter "Core" # projects whose name matches
pwsh scripts/Run-Tests.ps1 -FailFast             # stop on the first failure
```

### CI suites

Every suite runs `Run-Tests.ps1` exactly as below (with `-NoBuild` on the build job's output), so a
local run reproduces it.

| Workflow | Selection | Build slice |
|----------|-----------|-------------|
| `reusable-test-unit.yml` | `-Mode Unit` | every Unit project |
| `reusable-test-component.yml` | `-Mode Component` | every Component project |
| `reusable-test-postgres.yml` | `-Mode Integration -Tag Postgres` (sharded) | Postgres projects |
| `reusable-test-inmemory.yml` | `-Mode Integration -Tag InMemory` | InMemory projects |
| `reusable-test-rabbitmq.yml` | `-Mode Integration -Tag RabbitMQ` | RabbitMQ projects |
| `reusable-test-servicebus.yml` | `-Mode Integration -Tag AzureServiceBus` (sharded) | Service Bus projects and the ECommerce samples |
| `reusable-test-azureblob.yml` | `-Mode Integration -Tag AzureBlob` | Azure Blob projects |
| `reusable-test-integration.yml` | `-Mode Integration -Tag Integration` | in-process integration projects |

`ai-docs/test-sharding.md` covers slices and shards.

## Adding a test type

A new type must be taught to **every** reader of `<WhizbangTestType>` in the same pull request, or its
projects are silently skipped:

1. `scripts/Run-Tests.ps1`: an entry in `$WhizbangTestTypes` (its modes, whether `-Mode All` runs it,
   or what runs it instead), and each new mode in the `-Mode` and `-LogMode` `ValidateSet`.
2. `Directory.Build.targets`: `<WhizbangKnownTestTypes>`. A project declaring any other type, or a
   test project declaring none, fails its build (WHIZ601, WHIZ602).
3. `scripts/Test-SolutionTestProjects.ps1`: `$KnownTestTypes`.
4. `.github/scripts/Get-TestSlice.ps1`: a suite slice of that type, or an entry in `$UnslicedTypes`
   with the reason (plus the slice upload in `reusable-build.yml`).
5. CI: a `reusable-test-*.yml` suite running one of its modes, a job for it in `ci.yml`, and that job
   in `.github/scripts/Test-CiResult.ps1`'s `$script:Suites`, in the needs of `ci-result`,
   `test-results`, `publish-test-status` and `notify-cancelled`, and in the needs and success
   conditions of `prerelease-publish` and `release-publish`.
6. `scripts/Run-PR.ps1`: a step running it, when `-Mode All` runs it.
7. This document, `ai-docs/testing-tunit.md`, `ai-docs/testing-async-patterns.md` and
   `ai-docs/test-sharding.md`.

`.github/scripts/Test-WhizbangTestType.ps1` (run by "Test · Pipeline scripts") checks items 1 to 6:
it fails naming each type and each reader that does not know it, and each suite list that misses a
suite. The docs site also reads test projects: its test status is published per project, so check its
scripts handle the new project too.

## Moving a test between projects

Code and docs point at tests by path: about 6,000 `<tests>` tags in `src/`, plus ai-docs, READMEs,
plans and the docs site. Move tests only with `scripts/Move-TestReference.ps1`, which rewrites every
reference in the library and reports (or rewrites) the docs-site references; run it with `-WhatIf`
first. The link guard (`.github/scripts/Test-TestsTagLink.ps1`, run by "Test · Pipeline scripts")
fails on any `<tests>` tag naming a file that does not exist or a method the file does not declare,
so a missed relink cannot merge. Its baseline (`.github/scripts/tests-tag-link-baseline.txt`) lists
the tags that were already broken, each with a reason.

## Projects

### Unit (44)

`tests/`: `Whizbang.Central.Client.Tests`, `Whizbang.Central.Tests`, `Whizbang.CLI.Tests`, `Whizbang.Core.Tests`, `Whizbang.Core.Unit.DataProtection.Tests`,
`Whizbang.Core.Unit.Dispatcher.Tests`, `Whizbang.Core.Unit.Messaging.Tests`, `Whizbang.Core.Unit.Perspectives.Tests`,
`Whizbang.Core.Unit.Workers.Tests`, `Whizbang.Data.Schema.Tests`,
`Whizbang.Data.Tests`, `Whizbang.Documentation.Tests`, `Whizbang.Execution.Tests`,
`Whizbang.Generators.Tests`, `Whizbang.Hosting.AspNet.Tests`, `Whizbang.Hosting.Azure.ServiceBus.Tests`,
`Whizbang.Hosting.RabbitMQ.Tests`, `Whizbang.LanguageServer.Tests`, `Whizbang.Migrate.Tests`,
`Whizbang.Observability.Tests`, `Whizbang.Offloads.InMemory.Tests`,
`Whizbang.Partitioning.Tests`, `Whizbang.Policies.Tests`, `Whizbang.Sagas.Tests`, `Whizbang.SignalR.Tests`, `Whizbang.Storage.AzureBlob.Tests`, `Whizbang.TestAnalyzers.Tests`, `Whizbang.Testing.Tests`,
`Whizbang.Transports.AzureServiceBus.Tests`, `Whizbang.Transports.FastEndpoints.Tests`,
`Whizbang.Transports.HotChocolate.Tests`, `Whizbang.Transports.HotChocolate.Ids.Tests`, `Whizbang.Transports.Mutations.Tests`,
`Whizbang.Transports.RabbitMQ.Tests`, `Whizbang.Transports.Tests`.

The unit tests of `Whizbang.Core` are split across `Whizbang.Core.Tests` and the four `Whizbang.Core.Unit.*.Tests`
projects by folder, so that no one test compile dominates the build's memory (#2392): Dispatcher (Dispatcher, Security,
Dispatch, SystemEvents, Audit), Messaging (Messaging, Tags, Lifecycle, Transports), Perspectives (Perspectives, Lenses,
MultiStream, Scoping, Archival, Temporal), Workers (Workers, Routing, Startup, Capabilities, Health, Schema), and
`Whizbang.Core.Tests` for the rest. `Whizbang.Core.Unit.DataProtection.Tests` is not part of that split: it is a host of
its own for the subject key store startup check over a real generated registry (#2900), because an unscoped host counts
every receptor in its assembly and its protected receptors would stop every other host in a shared project from starting
without a key store. Namespaces stay `Whizbang.Core.Tests.*`. The `Unit` in the name keeps the assembly
name, and with it the namespace of its generated code, out of `Whizbang.Core`'s own namespaces (`Whizbang.Core.Dispatcher`
is a type, and `Whizbang.Core.Perspectives.System` would capture the generated code's `System.` names). A helper
used by more than one of them has one home and is linked into the others (`<Compile Include ... Link>`); a file that
holds tests is never linked, so a test that needs another test class's members lives in that class's project.

`samples/ECommerce/`: `ECommerce.BFF.API.Tests`, `ECommerce.BFF.API.Component.Tests` (a component project: it builds the BFF host), `ECommerce.Contracts.Tests`,
`ECommerce.IntegrationTests` (in-memory checks;
despite the name, a unit project),
`ECommerce.InventoryWorker.Tests`, `ECommerce.NotificationWorker.Tests`, `ECommerce.OrderService.Tests`,
`ECommerce.PaymentWorker.Tests`, `ECommerce.ShippingWorker.Tests`.

`samples/CustomerFanOut/`: `CustomerFanOut.Sample.Tests` (the fan-out sample through the public API).

### Component (20)

| Project | Purpose |
|---------|---------|
| `Whizbang.Central.Component.Tests` | The central service's endpoints on an in-process test server, called by the real client over an in-memory directory and key store (#2852) |
| `Whizbang.CLI.Component.Tests` | Component tests of the CLI audit that read and write the real file system (a temporary audit workspace and its fixtures), moved out of `Whizbang.CLI.Tests` |
| `Whizbang.Core.Component.Tests` | Component tests of `Whizbang.Core` (workers, dispatcher, lifecycle and perspective pipelines on real threads and hosted workers, and the tests that read files or measure the real clock), moved out of `Whizbang.Core.Tests` |
| `Whizbang.Documentation.Component.Tests` | Component tests of the documentation contracts that start hosted services and read files (the configuration-key manifest), moved out of `Whizbang.Documentation.Tests` |
| `Whizbang.Execution.Component.Tests` | Component tests of the executors (serial and parallel executors and pooled task sources on real worker loops and threads), moved out of `Whizbang.Execution.Tests` |
| `Whizbang.Generators.Component.Tests` | Component tests of the source generators that read and write the real file system (temporary docs folders and code-docs maps), moved out of `Whizbang.Generators.Tests`, and that run generated code on a thread of their own (the large-message-set JSON context and stream id extractor tests, #2840, #2859) |
| `Whizbang.Hosting.AspNet.Component.Tests` | Component tests of the ASP.NET Core hosting (real hosts, test servers, endpoints and middleware pipelines), moved out of `Whizbang.Hosting.AspNet.Tests` |
| `Whizbang.Hosting.Azure.ServiceBus.Component.Tests` | Component tests of the Azure Service Bus hosting readiness check that drive it from a second thread, moved out of `Whizbang.Hosting.Azure.ServiceBus.Tests` |
| `Whizbang.Migrate.Component.Tests` | Tests of the migration tool that read and write the real file system (temporary folders and files), moved out of `Whizbang.Migrate.Tests`; tests that start `git` moved to `Whizbang.Migrate.Integration.Tests` |
| `Whizbang.Observability.Component.Tests` | Component tests of observability that drive shared state from several threads at once, moved out of `Whizbang.Observability.Tests` |
| `Whizbang.Packages.Component.Tests` | A receiving service composed of every runtime package in `src/`, compiled with the generators: checks what holds across packages, such as every framework message type resolving by its wire name on receive (#3221). Component because it reads the project files under `src/` |
| `Whizbang.Partitioning.Component.Tests` | Tests of the partition router, moved out of `Whizbang.Partitioning.Tests`: the router class runs a concurrency check on several threads, so it is Component; the partition assigner's unit tests stay in `Whizbang.Partitioning.Tests` |
| `Whizbang.Sagas.Component.Tests` | Component tests of sagas that run watchdog delivery and routing through real hosted workers, moved out of `Whizbang.Sagas.Tests` |
| `Whizbang.Sequencing.Component.Tests` | Tests of the in-memory sequence provider, formerly the Unit project `Whizbang.Sequencing.Tests`: its one test class checks thread safety with concurrent callers, so the class, and with it the whole project, is Component |
| `Whizbang.Storage.AzureBlob.Component.Tests` | Component tests of the Azure Blob package that start a real host (the webhook source refused at start), moved out of `Whizbang.Storage.AzureBlob.Tests` |
| `Whizbang.Testing.Component.Tests` | Component tests of the testing library (awaiters, harnesses and in-memory transports on real threads and hosted workers, and trace assertions that read and write baseline snapshot files), moved out of `Whizbang.Testing.Tests` |
| `Whizbang.Transports.AzureServiceBus.Component.Tests` | Component tests of the Azure Service Bus transport (real receive loops, batch pipelines, throttles and liveness watchdogs against in-process client doubles), moved out of `Whizbang.Transports.AzureServiceBus.Tests` |
| `Whizbang.Transports.Component.Tests` | Component tests of the transport abstractions (in-process transport, transport manager and dispatcher bridge on real subscriptions and threads), moved out of `Whizbang.Transports.Tests` |
| `Whizbang.Transports.HotChocolate.Component.Tests` | Component tests of the HotChocolate transport that run a second async flow, moved out of `Whizbang.Transports.HotChocolate.Tests` |
| `Whizbang.Transports.RabbitMQ.Component.Tests` | Component tests of the RabbitMQ transport (real consumer threads, flush loops and drainers against in-process channel doubles), moved out of `Whizbang.Transports.RabbitMQ.Tests` |

### Integration (17)

| Project | Tags | Suite |
|---------|------|-------|
| `Whizbang.Data.EFCore.Postgres.Tests` | Postgres;Docker;Data | PostgreSQL (five shards) |
| `Whizbang.Data.Dapper.Postgres.Tests` | Postgres;Docker;Data | PostgreSQL |
| `Whizbang.Data.Postgres.DataProtection.Integration.Tests` | Postgres;Docker;Data | PostgreSQL (its own leg): live drains of protected events, kept out of the shared projects because a protected event read there stops their hosts from starting without a key store (#2918, as #2900) |
| `Whizbang.Central.Integration.Tests` | Postgres;Docker;Data | PostgreSQL (its own leg): the central service over a real key database, its directory tables, and services calling it in both hosting shapes (#2852); its Azure Key Vault backend against a Key Vault emulator (Lowkey Vault) in a container, and backend migration (#3065) |
| `Whizbang.Transports.RabbitMQ.Integration.Tests` | RabbitMQ;Docker;Messaging | RabbitMQ |
| `ECommerce.RabbitMQ.Integration.Tests` | RabbitMQ;Docker;Messaging;ECommerce | RabbitMQ |
| `ECommerce.Lifecycle.Integration.Tests` | RabbitMQ;Docker;Lifecycle | RabbitMQ |
| `Whizbang.Transports.AzureServiceBus.Integration.Tests` | AzureServiceBus;Docker;Messaging | Service Bus |
| `ECommerce.AzureServiceBus.Integration.Tests` | AzureServiceBus;Docker;Messaging;ECommerce | Service Bus |
| `ECommerce.InMemory.Integration.Tests` | Docker;ECommerce;InMemory | InMemory |
| `Whizbang.Storage.AzureBlob.Integration.Tests` | AzureBlob;Docker;Offloads | Azure Blob |
| `Whizbang.Archive.AzureBlob.Integration.Tests` | AzureBlob;Docker;Archive | Azure Blob |
| `Whizbang.Core.Integration.Tests` | Integration | Integration (general) |
| `Whizbang.Migrate.Integration.Tests` | Integration | Integration (general) |
| `Whizbang.Transports.FastEndpoints.Integration.Tests` | Integration | Integration (general) |
| `Whizbang.Transports.HotChocolate.Integration.Tests` | Integration | Integration (general) |
| `Whizbang.Testing.Integration.Tests` | Integration | Integration (general) |

Every integration project must carry a tag some suite selects: `.github/scripts/tests/Get-TestSlice.Tests.ps1`
fails otherwise.

### Benchmark (2) and Soak (1)

`benchmarks/Whizbang.Benchmarks` and `benchmarks/Whizbang.Benchmarks.Postgres` (BenchmarkDotNet:
`dotnet run -c Release` in the project), and `tests/Whizbang.Soak.Tests` (`pwsh scripts/Run-Soak.ps1`).
None is part of the pull request gate. `scripts/Test-SolutionTestProjects.ps1` lists the two kept
outside `Whizbang.slnx`, with the reason.

### NativeAot (2)

`tests/Whizbang.NativeAot.Integration.Tests` (#3121) is published with `PublishAot` and run as a native executable by
the `Test · Native AOT` job of `.github/workflows/ci.yml`, never on the JIT, where reflection works and the run would
prove nothing. That job is a required check: it runs whenever a change touches a path listed in
`.github/native-aot-paths.txt` and is otherwise skipped, which `Gate · CI result` counts as a pass. It is in
`Whizbang.slnx`, so the ordinary build compiles it. It reads its PostgreSQL server from `WHIZBANG_NATIVEAOT_POSTGRES`
and fails, rather than skips, without one. `ai-docs/aot-requirements.md` has the commands.

`tests/Whizbang.NativeAot.GraphQL.Tests` (#3142) is its GraphQL sibling: `Whizbang.Transports.HotChocolate` on
HotChocolate 16, published and run natively by `Test · Native AOT GraphQL` whenever a change touches
`.github/native-aot-graphql-paths.txt`. It needs no database. Its publish's trim and AOT warnings are held to
`native-aot-warnings.txt` in the project, a list that only shrinks, and the value-type filters HotChocolate cannot yet
run natively are expected-failure tests that fail once HotChocolate fixes them.

## Coverage configuration

Every test project references `Microsoft.Testing.Extensions.CodeCoverage`; each CI suite collects line
and branch coverage per test module (`Run-Tests.ps1 -ModuleCoverage`) and the quality job merges every
suite's `coverage-*` artifact. Settings: `codecoverage.config` and `codecoverage.runsettings`.

## Hang dumps

Every test project except the benchmarks references `Microsoft.Testing.Extensions.HangDump`, through
`Directory.Build.props` (and `samples/ECommerce/Directory.Build.props`), keyed on `WhizbangTestType`, so a
new project gets it without asking. Each CI suite runs with `Run-Tests.ps1 -HangDumpTimeout` (10 minutes for
the 20 and 30 minute suites, 15 for the 45 minute ones): a module with no test activity for that long prints
the tests still running, writes `dotnet_<pid>_hang.dmp` and the test list `dotnet_<pid>_hang.log` to its
`TestResults` (the process is `dotnet` under `dotnet test`), and is killed, so the suite fails with a dump instead of holding the job until its limit
cancels it with nothing to show (#2402). The suite uploads them as `hangdump-<suite>-<attempt>` when it
fails or is canceled; open the dump with `dotnet-dump analyze` (`clrstack -all`, `dumpasync`).

The timeout counts time with no test activity, not the module's whole run, so it stays far above any wait
a passing test makes and at most half the job's limit, so a module that starts late still dumps and uploads
before the job is canceled. `.github/scripts/tests/TestSuiteHangDump.Tests.ps1` fails a suite that does
not pass the timeout, passes one outside those bounds, or does not upload the dump, and runs a module whose
test never completes (`shapes/HangRunner`) under `dotnet test` to prove the dump fires. That proof matters: at
2.0.2 the extension accepted the options under `dotnet test` and never dumped; 2.2.3 does. 2.3.2 and later
abort the TUnit version in use (exit 134), so a bump of the extension or the platform has to pass that test.

### Stall reports

The platform prints the tests still running only after it has named the dump file, and naming it can throw: with
coverage, the TRX report and the crash dump on together, as the CI suites run, about one hang dump in six aborts
with a `BadImageFormatException` reading the entry assembly's attributes, and the module ends with no test list, no
dump and no TRX (#2733). So every test module also reports its own stalls, without the platform:
`tests/StalledTestReport.cs`, compiled into every test executable by `tests/Directory.Build.props`, tracks the
tests the module is running and, once no test has started or finished for `WHIZBANG_STALLED_TEST_REPORT_AFTER`,
writes them, longest first, to `<module>_<pid>_stalled.log` in `WHIZBANG_STALLED_TEST_REPORT_DIRECTORY` and to
standard error. `Run-Tests.ps1 -HangDumpTimeout` sets both, with half the hang dump timeout and `TestResults` under
the repository root, so the report is written while the hung test still runs; the run prints every report when it
ends, and the suites upload them with the hang dumps. Without a hang dump the report is off.

### Default test timeout

A test that waits on something that never completes used to hold its whole module: the keyed `[NotInParallel]` tests
queued behind it never started, and only the hang dump ended the module (#2733). Every test that sets no `[Timeout]`
of its own now runs under a default of **5 minutes**: `tests/DefaultTestTimeout.cs`, compiled into every test project
(samples included) by `Directory.Build.props` and `samples/ECommerce/Directory.Build.props`, keyed on
`WhizbangTestType` like the dumps, sets TUnit's default test timeout before any test is discovered. A hung test fails
by name (`Test '<name>' timed out after 00:05:00`), its TRX says so, and the module runs on. A `[Timeout]` on a test,
its class or its assembly still wins. The default bounds the test body; TUnit bounds `Before`/`After` hooks with its
own hook timeout (5 minutes), and the stall report and the hang dump still cover a hang anywhere else.

The value is measured, not guessed. Across eight merge queue runs (392,114 results, every suite, with coverage on),
the slowest test without a `[Timeout]` of its own took 180 s (`BrinIndexCandidatesTests`, which writes a
production-sized history, now carries an explicit 10-minute timeout saying so), and the next slowest 52 s. A test
that runs at exactly a backstop's length (one at 60 s on every run was waiting out a one-minute poll after a missed
signal) is a race to fix, not a test to make room for. The default stays below the shortest hang dump timeout any
suite takes (10 minutes), so it always fires first: the hang dump counts time with no test activity, which cannot
start before the hung test did.

`WHIZBANG_DEFAULT_TEST_TIMEOUT` overrides it for a run: `45s`, `10m` or `1h`, or `off` for no default while a
debugger is attached. Any other value is refused, so a misread setting never silently changes how long every test
may run. A test that legitimately needs longer gets an explicit `[Timeout]` with a comment giving the measured
duration; it never gets a longer default.

`.github/scripts/tests/DefaultTestTimeout.Tests.ps1` evaluates every project with MSBuild and fails a test project
that does not compile the file in, fails a default that is not shorter than every suite's hang dump timeout, and runs
`shapes/TimeoutRunner` under `dotnet test`: a test that never completes, with a test queued behind it on the same
`[NotInParallel]` key, must fail on the timeout by name while the queued test passes.

## The output of a failed run

`Run-Tests.ps1` shows a cut-down view of a failure, built from the shapes of output it knows, so a failure of another
shape (an error outside every test, a module that wrote no TRX) may be cut away. The full output is always kept (#3235),
and the summary names the file:

- With `-Coverage`, which runs each project on its own: `<project>_<time>_<pid>_failed-output.log` in the project's own
  `bin/<config>/<framework>/TestResults`.
- Otherwise every module runs under one `dotnet test`, whose output mixes them:
  `run-tests_<time>_<pid>_failed-output.log` in `TestResults` under the repository root. It is written line by line, so
  a run you interrupt keeps it too. A run that passes removes it.

## The string heap of the EF Core Postgres tests

An assembly's string literals share one heap of 16,777,215 bytes, and past it the project does not compile (CS8103).
`Whizbang.Data.EFCore.Postgres.Tests` is the largest test assembly, so its project file keeps two kinds of string out of
the heap (#3239): literals longer than 200 characters, and the paths of TUnit's generated files.
`UserStringHeapGuardTests` fails when the heap passes 85% of the limit and lists what fills it. When it does, lower the
literal length in the project file and in the guard, or split the project by area.

## Crash dumps

A test host process the runtime kills (an internal CLR error, an access violation, an `Environment.FailFast`)
never stops moving, so the hang dump never fires on it; before #2446 the suite was left with an exit code and
nothing else. Every test project except the benchmarks also references `Microsoft.Testing.Extensions.CrashDump`,
the same way as the hang dump, and each CI suite runs with `Run-Tests.ps1 -CrashDumpType Heap`: a module whose
process crashes writes `<module>_<pid>_crash.dmp` (named for the test module's own process, not `dotnet`) and the
tests that were still running, `<module>_<id>_crash.sequence.log`, to `TestResults` under the repository root,
and the run prints the tests that were running. The suite uploads them as `crashdump-<suite>-<attempt>` when it
fails or is canceled; open the dump with `dotnet-dump analyze` (`clrstack -all`, `pe`, `clrthreads`).

A heap dump holds the managed heap and every thread's stack, which is what a runtime crash needs, without a
full dump's copy of every mapped image; it is still about 200 MB for a one-test module, so it is uploaded only
for a failed or canceled job and kept 7 days. `.github/scripts/tests/TestSuiteCrashDump.Tests.ps1` fails a
suite that does not pass the type or does not upload the dump, and runs a module whose test calls
`Environment.FailFast` (`shapes/CrashRunner`) under `dotnet test`, with coverage and the hang dump on as every
suite runs, to prove the dump is written where the suites upload it from.
