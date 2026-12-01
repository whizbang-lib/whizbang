// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.MultiStream;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.Operations;

/// <summary>
/// The rebuild request handler records every rebuild it accepts in the operations ledger (#2724), whichever way the work
/// runs, so an operator's command and the integrity audit's repair get a row without opting in: a queued blue-green
/// rebuild is recorded for the background worker to claim, a rebuild run where it was received is recorded as running
/// here and finished with its outcome, and a rebuild recorded as a multi-stream run is recorded under the run's own id
/// for the run's completion to settle. The registration wires the ledger the handler, the queue and the operator query
/// share. No database: the ledger is an in-memory recorder.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveRebuildRequestHandler.cs</code-under-test>
[Category("Shard1")]
public class RebuildRequestsAreRecordedTests {
  private const string PERSPECTIVE = "Test.Balance";
  private static readonly Guid _request = Guid.Parse("019a2724-0000-7000-8000-0000000002ff");
  private static readonly Guid _a = Guid.Parse("019a2724-0000-7000-8000-0000000002a1");

  [Test]
  public async Task ABlueGreenRebuild_IsRecordedQueued_UnderTheIdDerivedFromTheRequestAsync() {
    var host = _host(withQueue: true);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.BlueGreen, RequestId: _request));
    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.BlueGreen, RequestId: _request));

    var (request, start) = host.Ledger.Requests.Single();
    await Assert.That(start).IsEqualTo(OperationStart.Queued);
    await Assert.That(request.OperationId).IsEqualTo(OperationIds.ForRebuild(_request, PERSPECTIVE));
    await Assert.That(request.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(request.StreamIds).IsNull();
    await Assert.That(request.Origin.RequestId).IsEqualTo(_request);
    await Assert.That(host.Rebuilder.Rebuilds).IsEmpty();
  }

  [Test]
  public async Task ARebuildRecordedAsARun_IsRecordedRouted_UnderTheRunsIdAsync() {
    var host = _host(withStore: true);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a],
      RequestId: _request, RequestedBy: OperationRequesters.INTEGRITY_AUDIT));

    var run = host.Runs.Recorded.Single();
    var (request, start) = host.Ledger.Requests.Single();
    await Assert.That(start).IsEqualTo(OperationStart.Routed);
    await Assert.That(request.OperationId).IsEqualTo(run.RunId)
      .Because("the operation id is the run id, so the run's completion settles the row and an operator reads one id");
    await Assert.That(run.RunId).IsEqualTo(OperationIds.ForRebuild(_request, PERSPECTIVE));
    await Assert.That(request.StreamIds).IsEquivalentTo([_a]);
    await Assert.That(request.Origin.RequestedBy).IsEqualTo(OperationRequesters.INTEGRITY_AUDIT);
  }

  [Test]
  public async Task AWholePerspectiveRebuildRecordedAsARun_IsRecordedAsEveryStream_NotAsTheListItsRunResolvedAsync() {
    var host = _host(withStore: true, resolvable: [_a, Guid.Parse("019a2724-0000-7000-8000-0000000002b2")]);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace));

    await Assert.That(host.Runs.Recorded.Single().StreamIds.Count).IsEqualTo(2);
    var (request, start) = host.Ledger.Requests.Single();
    await Assert.That(start).IsEqualTo(OperationStart.Routed);
    await Assert.That(request.StreamIds).IsNull()
      .Because("the operation asked for every stream; the run holds the resolved list, and the ledger row stays small");
    await Assert.That(request.Mode).IsEqualTo(RebuildMode.InPlace);
  }

  [Test]
  public async Task ARunWithNoStreams_RecordsNothingAsync() {
    var host = _host(withStore: true, resolvable: []);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace));

    await Assert.That(host.Runs.Recorded).IsEmpty();
    await Assert.That(host.Ledger.Requests).IsEmpty();
  }

  [Test]
  public async Task ARebuildRunHere_IsRecordedRunning_AndFinishedWithItsOutcomeAsync() {
    var host = _host();

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a]));

    var (request, start) = host.Ledger.Requests.Single();
    await Assert.That(start).IsEqualTo(OperationStart.RunHere);
    await Assert.That(request.Mode).IsEqualTo(RebuildMode.InPlace);
    await Assert.That(request.StreamIds).IsEquivalentTo([_a]);
    var finish = host.Ledger.Finishes.Single();
    await Assert.That(finish.OperationId).IsEqualTo(request.OperationId);
    await Assert.That(finish.State).IsEqualTo(OperationState.Succeeded);
    await Assert.That(finish.Outcome).IsEqualTo(new OperationOutcome(1, 0, 0, 0, 0, 0, 0));
    await Assert.That(finish.Reason).IsNull();
    await Assert.That(finish.RetryAfter).IsNull();
  }

  [Test]
  public async Task ARebuildRunHereThatRefusesItsStreams_IsFinishedRefused_WithTheRebuildsErrorAsync() {
    var host = _host(refuse: true);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a]));

    var finish = host.Ledger.Finishes.Single();
    await Assert.That(finish.State).IsEqualTo(OperationState.Refused);
    await Assert.That(finish.Reason).IsEqualTo("state-based");
    await Assert.That(finish.Outcome!.Refused).IsEqualTo(1);
  }

  [Test]
  public async Task TheSameRequestTwice_IsRunHereOnceAsync() {
    var host = _host();
    var command = new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a], RequestId: _request);

    await host.Handler.HandleAsync(command);
    await host.Handler.HandleAsync(command);

    await Assert.That(host.Rebuilder.Rebuilds.Count).IsEqualTo(1)
      .Because("a redelivered request finds its operation already recorded, as a redelivered run does");
  }

  [Test]
  public async Task ARebuildRunHereThatThrows_IsFinishedFailed_AndTheErrorStillReachesTheCallerAsync() {
    var host = _host(failWith: new InvalidOperationException("the read model's table is missing"));

    await Assert.That(async () => await host.Handler.HandleAsync(
        new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a])))
      .Throws<InvalidOperationException>();

    var finish = host.Ledger.Finishes.Single();
    await Assert.That(finish.State).IsEqualTo(OperationState.Failed);
    await Assert.That(finish.Reason!).Contains("the read model's table is missing");
    await Assert.That(finish.Outcome).IsNull();
  }

  [Test]
  public async Task ARebuildRunHereThatIsCanceled_IsHandedBackForTheWorkerAsync() {
    var host = _host(failWith: new OperationCanceledException("the host is stopping"));
    using var stopping = new CancellationTokenSource();
    host.Rebuilder.OnRebuild = stopping.Cancel;

    await Assert.That(async () => await host.Handler.HandleAsync(
        new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a]), stopping.Token))
      .Throws<OperationCanceledException>();

    await Assert.That(host.Ledger.Releases.Single()).IsEqualTo(host.Ledger.Requests.Single().Request.OperationId)
      .Because("a rebuild cut short by a stop is handed back, and the background worker runs it from the ledger");
    await Assert.That(host.Ledger.Finishes).IsEmpty();
  }

  [Test]
  public async Task ARebuildRunHereThatIsCanceledOnItsOwn_IsFinishedFailedAsync() {
    var host = _host(failWith: new OperationCanceledException("a timeout inside the rebuild"));

    await Assert.That(async () => await host.Handler.HandleAsync(
        new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a])))
      .Throws<OperationCanceledException>();

    await Assert.That(host.Ledger.Finishes.Single().State).IsEqualTo(OperationState.Failed);
    await Assert.That(host.Ledger.Releases).IsEmpty();
  }

  [Test]
  public async Task WithoutALedger_ARebuildRunsHere_AsBeforeAsync() {
    var host = _host(withLedger: false);

    await host.Handler.HandleAsync(new RebuildPerspectiveCommand([PERSPECTIVE], RebuildMode.InPlace, IncludeStreamIds: [_a]));

    await Assert.That(host.Rebuilder.Rebuilds.Single()).IsEqualTo("Streams:" + PERSPECTIVE);
  }

  [Test]
  public async Task TheRegistration_SharesOneLedger_BetweenTheHandlerTheQueueAndTheOperatorQueryAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    // The framework's stand-in, which the data layer's ledger replaces whatever the order
    services.AddSingleton<IOperationLedger>(NullOperationLedger.Instance);
    services.AddSingleton(new PostgresArchiveConnection(_ => throw new InvalidOperationException("not opened"), null));
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_a, "test", "test-host", 1));
    services.AddRebuildCommandHandling();
    services.AddRebuildCommandHandling();
    await using var sp = services.BuildServiceProvider();

    var ledger = sp.GetRequiredService<IOperationLedger>();
    await Assert.That(ledger).IsTypeOf<PgOperationLedger>();
    await Assert.That(sp.GetRequiredService<IOperationLedgerStore>()).IsSameReferenceAs(ledger);
    await Assert.That(sp.GetRequiredService<RebuildBackgroundQueue>().Store).IsSameReferenceAs(ledger);
    await Assert.That(sp.GetServices<IOperationLedger>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task TheRetention_IsBoundFromConfiguration_AndDefaultsToSevenDaysAsync() {
    static OperationLedgerOptions _bind(Dictionary<string, string?> values) {
      var services = new ServiceCollection();
      services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
      services.AddRebuildCommandHandling();
      using var sp = services.BuildServiceProvider();
      return sp.GetRequiredService<IOptions<OperationLedgerOptions>>().Value;
    }

    await Assert.That(_bind([]).FinishedRetention).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(_bind(new() { ["Whizbang:Operations:FinishedRetention"] = "2.00:00:00" }).FinishedRetention)
      .IsEqualTo(TimeSpan.FromDays(2));
    await Assert.That(_bind(new() { ["Whizbang:Operations:FinishedRetention"] = "soon" }).FinishedRetention)
      .IsEqualTo(TimeSpan.FromDays(7)).Because("a value that is not a duration leaves the default");
  }

  // --- helpers ----------------------------------------------------------------------------------

  private sealed record Host(PerspectiveRebuildRequestHandler Handler, RecordingLedgerStore Ledger, RecordingRebuilder Rebuilder, CapturingRuns Runs);

  private static Host _host(bool withQueue = false, bool withStore = false, bool withLedger = true, IReadOnlyList<Guid>? resolvable = null,
      bool refuse = false, Exception? failWith = null) {
    var ledger = new RecordingLedgerStore();
    var rebuilder = new RecordingRebuilder { Resolvable = resolvable, Refuse = refuse, FailWith = failWith };
    var runs = new CapturingRuns();
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRebuilder>(rebuilder);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new OneRunnerRegistry(PERSPECTIVE));
    if (withLedger) {
      services.AddSingleton<IOperationLedgerStore>(ledger);
    }
    if (withQueue) {
      services.AddSingleton(new RebuildBackgroundQueue(ledger));
    }
    if (withStore) {
      services.AddSingleton<IMultiStreamCommandStore>(runs);
    }
    var sp = services.BuildServiceProvider();
    return new Host(new PerspectiveRebuildRequestHandler(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance),
      ledger, rebuilder, runs);
  }

  internal sealed class RecordingRebuilder : IPerspectiveRebuilder {
    public List<string> Rebuilds { get; } = [];
    public IReadOnlyList<Guid>? Resolvable { get; init; }
    public bool Refuse { get; init; }
    public Exception? FailWith { get; init; }
    public Action? OnRebuild { get; set; }

    public Task<IReadOnlyList<Guid>?> ResolveStreamIdsAsync(string perspectiveName, CancellationToken ct = default) => Task.FromResult(Resolvable);

    private Task<RebuildResult> _record(string what, string perspectiveName) {
      Rebuilds.Add(what + ":" + perspectiveName);
      OnRebuild?.Invoke();
      if (FailWith is not null) {
        throw FailWith;
      }
      return Task.FromResult(Refuse
        ? new RebuildResult(perspectiveName, 0, 0, TimeSpan.Zero, false, "state-based") { StreamsRefused = 1 }
        : new RebuildResult(perspectiveName, 1, 1, TimeSpan.Zero, Success: true, Error: null));
    }

    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) => _record("Streams", perspectiveName);
    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin, CancellationToken ct = default) =>
      _record("Streams", perspectiveName);
    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) => _record("BlueGreen", perspectiveName);
    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) => _record("BlueGreen", perspectiveName);
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) => _record("InPlace", perspectiveName);
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) => _record("InPlace", perspectiveName);
    public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
  }

  private sealed class OneRunnerRegistry(string registered) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => throw new NotSupportedException();
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new PerspectiveRegistrationInfo(registered, $"global::{registered}", "global::Test.Model", [])];
    public IReadOnlySet<Whizbang.Core.Messaging.LifecycleStage> LifecycleStagesWithReceptors => new HashSet<Whizbang.Core.Messaging.LifecycleStage>();
    public IReadOnlyList<Type> GetEventTypes() => [];
  }

  internal sealed class CapturingRuns : IMultiStreamCommandStore {
    public List<MultiStreamRun> Recorded { get; } = [];

    public Task<bool> RecordRunAsync(MultiStreamRun run, CancellationToken cancellationToken) {
      Recorded.Add(run);
      return Task.FromResult(true);
    }

    public Task<IReadOnlyList<MultiStreamWorkItem>> ClaimAsync(MultiStreamClaim claim, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<MultiStreamRunCompletion>> CompleteAsync(
        Guid instanceId, IReadOnlyList<MultiStreamOutcome> outcomes, int maxAttempts, TimeSpan releaseDelay, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
    public Task<MultiStreamRunStatus?> ReadRunAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<int> PurgeCompletedAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken) => throw new NotSupportedException();
  }
}
