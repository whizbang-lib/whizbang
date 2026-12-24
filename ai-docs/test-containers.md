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
Tests whose own `[Timeout]` passes during a cold pull still fail; pre-pulling the fixture images before the tests run
(in `scripts/Run-Tests.ps1`, outside every test timeout) is the remaining step and is not done here, since it adds a pull
to every leg.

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

A container per test is `await using var container = await ReaperFreeContainers.StartAsync(...)`. A TUnit data source
never starts anything in its constructor: implement `IAsyncInitializer` (not `IAsyncDiscoveryInitializer`).

Fixtures that start containers with a plain `docker run` or `docker compose` (`SharedPostgresContainer`,
`SharedRabbitMqContainer`, the Service Bus emulator) are outside Testcontainers and keep their own lifecycle; see
`ci-image-mirror.md` for how they name their images.
