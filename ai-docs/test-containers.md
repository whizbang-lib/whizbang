# Test containers

> **Purpose**: the one policy every Testcontainers fixture in this repository follows, why, and how to add one.
> Read this before writing or changing a fixture that starts a container or a network.

## The policy

Every Testcontainers resource a test or sample starts goes through
`Whizbang.Testing.Containers.ReaperFreeContainers` (#3275):

| Rule | How the helper keeps it |
|---|---|
| **No resource reaper** | `WithCleanUp(false)` on the builder and `TestcontainersSettings.ResourceReaperEnabled = false` for the process, so a module builder's own inner resources want none either. CI also sets `TESTCONTAINERS_RYUK_DISABLED: 'true'` in every suite (guarded by `CiImages.Tests.ps1`). |
| **Explicit disposal** | A container is started with `WithAutoRemove(true)`: Docker removes it when its disposal stops it. A network from `CreateNetworkAsync` is deleted when the returned `ReaperFreeNetwork` is disposed. A resource shared by a whole run lives in a `SharedTestResource<T>`, which disposes it when the process exits. |
| **A failed start leaves nothing** | Each start labels its container `whizbang.test.container-start=<unique>`. On any failure the container is disposed and everything with that label is removed, including a container whose create the Docker client gave up on and so never learned the id of. |
| **Readiness by a real round trip** | `StartAsync` takes a readiness callback (a query, an HTTP request, a key listing) and returns only once it has answered. A listening port or a log line is not readiness. |
| **A failure surfaces once, with its cause** | The failure names the resource and keeps the cause as the inner exception: `TimeoutException` when the start deadline passed, `InvalidOperationException` otherwise; the caller's own cancellation is rethrown as it is. A `SharedTestResource<T>` starts once: the first test gets the failure itself, every later test fails at once naming it. |
| **Docker gets as long as the start does** | Every Docker API request may run as long as the start deadline (`PatientDockerEndpoint`), not Docker.DotNet's default 100 seconds. The endpoint is marked with the timeout so Testcontainers' per-process client cache gives each deadline a client of its own (#3300). |

The build enforces the entry point: **WHIZ615** (`src/Whizbang.TestAnalyzers`, loaded by every test and sample
project) is an error on any `Build()` of a Testcontainers builder (`IAbstractBuilder`, so module builders and
networks too) in test code. Hand the builder to the helper unbuilt.

## Why: the 2026-12-22 merge-queue run

With the queue's 27 coverage legs running at once on three build servers, four suites failed on container starts and
none on product code. All four began with the Docker daemon taking longer than 100 seconds to answer
`POST /containers/create`:

- **pg-central** (Lowkey Vault): the resource reaper's create timed out; the reaper stayed `Created` under its
  process-fixed name `testcontainers-ryuk-<session>`, and every later container of the process failed at once with a
  name `Conflict` (5 tests).
- **Azure Blob**: the same reaper timeout failed Azurite's start, and the fixture kept the unstarted container, so the
  other 23 tests failed with "Could not find resource 'AzuriteContainer'".
- **EF Core shard 2**: the pooler's own create timed out at 100 seconds and was reported as missing its three-minute
  deadline, because a `TaskCanceledException` is an `OperationCanceledException`.
- **Azure Service Bus integration** (docker compose, not Testcontainers): the emulator's setup ran in its TUnit data
  source's constructor, which TUnit calls during test discovery. Under load the setup took longer than TUnit's
  five-minute discovery deadline, so the run ended as "test session failure" with 0 tests and no cause, while the
  emulator came up. The setup now runs in `IAsyncInitializer.InitializeAsync`, before the first test that uses it.

In those four failures the image was already present and the time went to the create itself on a busy daemon. The cure
is not to give up on a create the daemon is still completing, to bound the whole start by one deadline, and to have one
fewer container (the reaper) to create.

A cold image pull is the other slow start. Verifying this change, the Lowkey Vault image was missing on one build server
and its pull under load ran past five minutes (the same pull took 83 seconds later on a quiet host). The default start
deadline is therefore 15 minutes, and a shared resource's start keeps running when a test that waited on it times out.
`scripts/Run-Tests.ps1` pulls the images the selected projects' fixtures start before any test runs, and every test that
can wait on a shared start has a timeout that outlasts it (#3309, below).

## Why the patient endpoint did not work at first (#3300)

After #3275 five pooler tests still failed together on a loaded build server, three of them at exactly 1m 40s: Docker.DotNet's
100-second request timeout, which `PatientDockerEndpoint` was meant to replace. Testcontainers keeps one Docker client per
endpoint address for the whole process (`DockerApiClient`'s static cache, keyed by `IDockerEndpointAuthenticationConfiguration.Endpoint`),
created by whichever resource is built first. Every `new ContainerBuilder(...)` builds one first: `ContainerBuilder.Init()`
calls `WithPortForwarding()`, whose `PortForwardingContainer` is built in a static constructor on the discovered endpoint
with the default timeout. So the discovered address always held a 100-second client before any start, and a patient
endpoint under the same address got that client. A container create that took more than 100 seconds on a busy daemon was
given up on, the start failed minutes before its own deadline, and the create could still complete on the daemon.

The patient endpoint now reports the discovered address with a query naming its request timeout
(`?whizbang-request-timeout=<ticks>`): a cache key of its own per deadline, with the scheme and host Testcontainers reads
the container's host name from unchanged, while the client it configures still connects to the discovered address.
`ReaperFreeContainersDockerClientTests` holds it: a stand-in daemon that never answers, so a start ends only when its own
client's request timeout gives up, with Testcontainers' default client already built for that endpoint.

## Networks and the dedicated server (#3301)

Two paths were still outside the deadline after #3300:

- **`ReaperFreeContainers.CreateNetworkAsync`** built its network on Testcontainers' default client, so a create on a
  loaded host gave up at 100 seconds. It now takes the patient endpoint and the start deadline like a container start, a
  failed create is removed by name, and the failure names the network (`TimeoutException` past the deadline, otherwise
  `InvalidOperationException`). Testcontainers makes the first system-info request of every client under one
  process-wide lock (`DockerApiClient.RuntimeInitialized`), so one slow request on a 100-second client holds back every
  other start in the process, which the stand-in daemon showed: while a held network create waited, the #3300 start
  cases in the same run timed out too.
- **`DedicatedPostgresServer`** (EF Core tests) starts its server with the `docker` command, since it needs a fixed host
  port across a restart and labels the cross-process sweep reads. It waited for "init process complete" and then the
  next "ready to accept connections". The image writes the first to standard output and the real server's ready line to
  standard error, and `docker logs --follow` hands the two streams to two pipes read on two threads: when the error
  reader got the ready line first, the wait missed the only line that would ever end it. A follower that starts late,
  as every docker command does on a loaded host, gets both backlogs at once, which is when that happens.
  `PostgresLogReadiness` now counts a ready line only after a "listening on IPv4/IPv6 address" line in the same stream
  (the init server listens only on its socket), a log that ends first fails the start with its last lines, the start is
  bounded by `ReaperFreeContainers.DefaultStartDeadline`, and a canceled docker command is killed rather than left to
  create a container after its test has ended.

The sweep tests (`DedicatedPostgresServerSweepTests`) run the sweep itself against stand-ins that are only created: on
the loaded build server each docker command took one to two and a half minutes, and starting stand-ins and then a whole
server was more commands in a row than the five-minute test timeout holds.

## One bound per start: hooks, tests and the emulators (#3306)

A full coverage run on loaded build servers (load average about 60 on 12 cores) after #3301 failed three suites on
bounds that were shorter than the starts they waited on, none on product code:

- **EF Core shard 3**: `RoleAssignmentDatabaseRestartChaosTests.ProvisionAsync`, a `[Before(Class)]` hook, failed with
  "exceeded timeout of 300000ms". That is TUnit's default hook timeout; the dedicated server it was starting had fifteen
  minutes.
- **EF Core shard 2**: two pooler tests failed at the pooler's own three-minute deadline (with a two-minute port wait
  inside it), while every other start had fifteen.
- **Service Bus e-commerce** (76 of 99 failed): the shared emulator's setup failed with a bare "A task was canceled". Its
  startup budget of 240 seconds passed while `docker compose down` was still removing a stale emulator, and its readiness
  wait had a fixed 180 seconds of its own on top.

The rule now: **a start has one bound, its deadline, and nothing that waits on it gives up first.**

| What waits | Its bound | Where |
|---|---|---|
| Any TUnit hook of any test project | At least `DefaultHookTimeout.Floor`: two start deadlines in a row (a pull and a start, or a server and a pooler in front of it) plus five minutes of the hook's own work | `tests/DefaultHookTimeout.cs`, compiled into every test project like `DefaultTestTimeout.cs`. An assembly attribute raises each hook's timeout as TUnit registers it. TUnit bounds a hook by the closest `[Timeout]` on the hook, its class or its assembly (a class's *test* timeout included), else by its five-minute default; every one of those is raised to the floor. |
| A test whose own body can wait on a container start, a shared one included | `[ContainerStartTimeout(work)]`: the start deadline plus the test's own work | `Whizbang.Testing.Containers.ContainerStartTimeoutAttribute`, a TUnit `TimeoutAttribute`; WHIZ616 fails the build without it (#3309) |
| The pooler | `ReaperFreeContainers.DefaultStartDeadline`; its port wait gets the same deadline | `PgBouncerPooler` |
| The Service Bus emulators | The image pull and then the startup each get `DefaultStartDeadline`; a missed startup is a `TimeoutException` naming the step it stopped in; the readiness poll has no bound of its own | `SharedFixtureSource` (sample), `ServiceBusEmulatorFixtureSource` (transport), both through `ServiceBusEmulatorHost` |

Held by `DefaultHookTimeoutTests` (reads the timeout TUnit registered for real hooks: none of its own, a class timeout of
one second, a hook timeout longer than the floor), `ContainerStartTimeoutAttributeTests`, the pooler and emulator
deadline cases, and `DefaultTestTimeout.Tests.ps1` (the file is compiled into every test project). The floor's start
deadline is a constant in the shared file, because not every test project references Whizbang.Testing;
`DefaultHookTimeoutTests` holds it equal to `DefaultStartDeadline`.

A hook that ignores its `CancellationToken` is not bounded by TUnit at all: TUnit's hook timeout only cancels the token.
Most hooks here take none, so the starts' own deadlines are what end them.

CI's hang dump timeout follows the same rule (#3311): every suite whose test projects start containers dumps a module
only after 20 minutes with no test activity, the start deadline plus a five-minute margin, so a module whose only
activity is one long start fails naming its step before it can be dumped. Each such job's limit is at least twice that,
so a late hang still dumps and uploads before the job is canceled. `.github/scripts/tests/TestSuiteHangDump.Tests.ps1`
reads the deadline from `tests/DefaultHookTimeout.cs`, finds the container suites from the projects they select, and
fails if either bound is broken.

## Shared starts, and the images before them (#3309)

A test that waited on a *shared* resource's first start (Azurite, Lowkey Vault, through `SharedTestResource`) ran under
the default five-minute test timeout, so a cold pull failed it as "timed out" while the start carried on for later tests.
Any test that can reach the start may be the one that waits, so the list is not kept by hand:

- **WHIZ616** (`src/Whizbang.TestAnalyzers`, in every test and sample project) follows each method marked
  `[WaitsOnContainerStart]` back through the project's own calls to every test whose body can reach it, and is an error
  on one whose closest timeout is not `[ContainerStartTimeout]`. `ReaperFreeContainers.StartAsync` and
  `ServiceBusEmulatorHost.StartAsync` are marked; a fixture built on them needs nothing, a `SharedTestResource<T>` whose
  start function calls one included. A class that inherits contract tests from Whizbang.Testing (`[InheritsTests]`) and
  waits in an override takes the attribute itself.
  A wait written another way (a dedicated server started with `docker run`), or a helper in an assembly of its own,
  carries the attribute itself.
- **Only the test body counts.** TUnit runs hooks, test class constructors and data source initializers outside the test's
  timeout, so a start waited on there needs no attribute (hooks have the floor above).
- **The images are pulled first.** `scripts/lib/TestFixtureImages.psm1` reads from the source which images the selected
  projects' fixtures start, and `Run-Tests.ps1` pulls those Docker does not have before `dotnet test` starts. An image is
  therefore a constant of an `*Images` class in `src/Whizbang.Testing/Containers` (or a digest-pinned constant of the
  project); `.github/scripts/tests/TestFixtureImages.Tests.ps1` refuses one written into a builder. A project run on its
  own (`dotnet run`) still pulls inside the start, within the start's deadline.

The shared PostgreSQL and RabbitMQ containers are not marked: their setups give up by themselves after two minutes, inside
every test timeout, and name what they waited for.

## One run, one Service Bus emulator (#3308)

Both Service Bus fixtures used names fixed per machine (containers, compose project, compose file, host ports). On a
machine that runs several suites at once, a second run with the same configuration joined the first one's emulator and
read its messages, and one with another configuration ran `docker compose down -v` on it mid-run. The transport fixture
also ran `docker network prune`, which removes a network another run has created and not yet used.

`ServiceBusEmulatorHost` starts both now. Each run holds a **slot** (`HostSlot`) for as long as it uses the emulator, and
everything docker knows the emulator by is named after the suite and the slot: `whizbang-test-servicebus-<suite>-<slot>`.

- **The hold is a listening loopback port** (21700 to 21715 for the sample, 21720 to 21735 for the transport tests). The
  operating system gives a port to one process and takes it back when the process ends, however it ends, so there is no
  lock file to go stale after a killed run and no age or heartbeat to tune. A port also has the right reach: the fixtures
  connect to `localhost`, so the runs that could meet are the ones that share its ports, in whatever checkout, runner or
  temporary directory.
- **Runs that follow each other reuse the emulator.** A run takes the lowest free slot, so on an idle machine that is slot
  0, whose emulator the last run left running. It is reused when it runs the same configuration beside the current SQL
  Server image, and replaced otherwise; nobody else can be using it.
- **An emulator to reuse is first asked whether it still works** (`StartAsync(isHealthy, ...)`), and replaced when it does
  not. Its status and its log do not show every fault: one kept serving its own topics for hours while each send to a topic
  it lacked waited 30 seconds and then timed out ("Waiting for cache refresh timed out"), so
  `UnroutableFlippedCommand_NoEntityProvisioned_LoudTypedFailureAtPublishAsync` failed in every run that reused it. The
  transport suite's check sends to a missing topic; a healthy emulator says "not found" in half a second, at any age.
- **An emulator is not reused for ever** (#3381). One that has run longer than `MaxReuseAge` (12 hours) is replaced. An
  emulator up for 43 hours refused every send and receive as throttled (`ServiceBusy`, error 50002) and never recovered. Why
  it starts is not known; the age only keeps a run from reaching a state seen on a much older one.
- **An emulator that starts refusing during a run is named at the next test** (`ServiceBusThrottleGuard`). The client
  retries a refusal inside the call, so a test sees only its own timeout; the guard listens to the client's event source
  instead. After a refusal, the next test first makes a round trip on `emulator-check`, a topic no test uses. If that is
  refused too, that test and every later one fails at once with the cause, and the emulator is removed when the run ends.
  If it succeeds, the refusal is forgotten, since a healthy emulator may throttle for a moment.
- **Only slot 0's emulator outlives its run**, and only after it has carried a message (`KeepForReuse`). The others exist
  because runs overlapped and are removed when their run ends, so an idle machine keeps one emulator per suite, as before.
- **Docker picks the host port**, and the compose file lives beside the test assembly.

Per-run names with no reuse would have been simpler still, but every run would then pay for a start (SQL Server, the
emulator's entities and a settling wait). A lock file or a container label as the lease would need a rule for a run that
died holding it.

A run killed before it could dispose leaves its emulator running; the next run in its slot reuses or replaces it.
Containers named with a port (`whizbang-test-servicebus-5682`) are from before this change. Nothing here touches them;
remove them by hand (or with `Run-Tests.ps1 -CleanupOnly` on a machine no run is using) once no older checkout is in use.

## A dedicated server's start names its step (#3313)

After #3301/#3306 one EF Core coverage shard failed `RoleAssignmentDatabaseRestartChaosTests` at the dedicated server's
fifteen-minute deadline with "A task was canceled" and a list of every step it might have been in. The build server's
Docker events for that container showed where the time went:

| Time (UTC) | Daemon event | Since the start began |
|---|---|---|
| about 10:11:53 | the start begins (sweep, then `docker run`) | 0 |
| 10:18:44 | the anonymous data volume is created | about 6m 50s |
| 10:25:08 | the container is created | about 13m 15s |
| 10:25:30 | the container is started; `docker run` returns | about 13m 40s |
| 10:26:53 | the deadline passes: `docker rm --force` (kill) | 15m |
| 10:32:26 | the container dies (exit 137), five and a half minutes after the kill | |

So `docker run` itself took nearly fourteen minutes on a daemon starved for disk (12 cores, load average above 40, I/O
pressure "full" near 20%), and the server had a minute and a half to initialize. Nothing in the fixture hung; the
failure just did not say so. Two changes:

- **A start that runs out of time names the one step it was in**, how long it had been in that step, and the last
  lines that step printed: the sweep's `docker ps` or `docker rm`, `docker run` (whose output shows a pull), or the
  first start's log. The docker commands go through a `DockerProcess` seam that streams each line as it is written, so
  `DedicatedPostgresServerStepTests` holds each step on a fake clock and reads the failure, with no daemon and no timing.
- **A server is removed with its data volume** (`docker rm --force --volumes`, in the removal and in the sweep). The
  image declares one, and a removal without it left one per server: 183 dangling volumes (17 GB) on that build server,
  whose disk was 89% full, adding to the I/O the daemon was starved of. Volumes already left behind are not the
  fixture's to find, since nothing ties them to it once their container is gone; `docker volume prune` on the build
  servers clears them.

## The trade-off

Without the reaper nothing removes a container when a test process is killed (a hang dump, a canceled job). Docker
removes a container on disposal and the shared ones at process exit, which covers every run that ends. A killed run on
a persistent host leaves its containers running; they carry the `whizbang.test.container-start` label, so
`docker ps -aq --filter label=whizbang.test.container-start | xargs docker rm -f` removes them.

## Adding a fixture

```csharp
// One container for the whole run
private static readonly SharedTestResource<AzuriteContainer> _azurite = new("Azurite", cancellationToken =>
  ReaperFreeContainers.StartAsync(
    new AzuriteBuilder(image).WithCommand("--skipApiVersionCheck"),   // unbuilt
    "Azurite",
    static (azurite, ready) => new BlobServiceClient(azurite.GetConnectionString()).GetPropertiesAsync(ready),
    cancellationToken));

public static async Task<string> EnsureStartedAsync(CancellationToken ct) =>
  (await _azurite.GetAsync(ct)).GetConnectionString();
```

A container per test is `await using var container = await ReaperFreeContainers.StartAsync(...)`. Such a test takes `[ContainerStartTimeout(<its own work, ms>)]` rather than `[Timeout]`, so it outlasts the start (#3306); a hook needs nothing, every hook already outlasts its starts. A TUnit data source
never starts anything in its constructor: implement `IAsyncInitializer` (not `IAsyncDiscoveryInitializer`).

Fixtures that start containers with a plain `docker run` or `docker compose` (`SharedPostgresContainer`,
`SharedRabbitMqContainer`, `ServiceBusEmulatorHost`) are outside Testcontainers and keep their own lifecycle; see
`ci-image-mirror.md` for how they name their images.

## A RabbitMQ fixture runs on a virtual host of its own (#2973)

The shared broker outlives every test process. A durable queue a suite declares on the default virtual host stays there and
collects what later suites publish: about two weeks of runs left 2,323 queues holding 36,387 messages on one build server,
and each publish to a shared test exchange was copied into every one of them. So a fixture takes its own:

```csharp
[Before(Test)]
public async Task SetupAsync() => _virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("orders");

[After(Test)]
public async Task CleanupAsync() => await _virtualHost.DisposeAsync();   // awaited: the process may exit on a task left running
```

- `_virtualHost.ConnectionString` reaches it. Disposing deletes it with every queue and exchange in it.
- A killed run never disposes. The first virtual host a process creates on a broker first removes the ones left by earlier
  runs: named `whizbang-test-<purpose>-<created>-<id>`, older than `StaleAfter` (6 hours), and with no connection open. A
  virtual host with any other name is never touched.
- A suite that is about the default virtual host opts out with `UseDefaultVirtualHost`, or reads
  `SharedRabbitMqContainer.DefaultVirtualHostConnectionString`. It then cleans up after itself.
- A broker of a fixture's own works too: `RabbitMqTestVirtualHost.CreateAsync(managementApi, broker, "orders")`.
