// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #3186: what waits on a rewrite of every row of a perspective's table (a protected member's change of stored form) is
/// told before a whole rebuild replays anything, and settled once it rewrote every row: a blue-green rebuild after its
/// swap, an in-place one only when it refused no stream, whose row it would leave as it was. A rebuild of named streams,
/// and a rebuild that fails, settle nothing; a settlement that fails is logged and never fails the rebuild.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRebuilder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/IPerspectiveRewriteSettlement.cs</code-under-test>
public partial class PerspectiveRebuilderBlueGreenTests {
  [Test]
  public async Task Settlement_AWholeBlueGreenRebuild_BeginsBeforeItReplays_AndSettlesAfterItsSwapAsync() {
    var swapper = new FakeSwapper();
    var settlement = new RecordingSettlement();
    var fixture = new Fixture(swapper, settlement: settlement);
    fixture.Add(_a, 1);
    fixture.Add(_b, 2);
    settlement.Observe = () => $"{fixture.Runner.Runs.Count} runs, swapped {swapper.Calls.Exists(c => c.StartsWith("swap", StringComparison.Ordinal))}";

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(settlement.Calls).IsEquivalentTo(
      [$"begin {PERSPECTIVE}: 0 runs, swapped False", $"settle {PERSPECTIVE}: 2 runs, swapped True"]);
  }

  [Test]
  public async Task Settlement_ABlueGreenRebuildThatRefusedAStream_StillSettles_ForTheSwapDropsItsRowAsync() {
    var swapper = new FakeSwapper();
    var settlement = new RecordingSettlement();
    var fixture = new Fixture(swapper, settlement: settlement, coordinator: new StateBasedCoordinator(_b));
    fixture.Add(_a, 1);
    fixture.Add(_b, 2);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.StreamsRefused).IsEqualTo(1);
    await Assert.That(settlement.Calls).Contains($"settle {PERSPECTIVE}: ");
  }

  [Test]
  public async Task Settlement_AWholeInPlaceRebuild_SettlesOnlyWhenItRefusedNoStreamAsync() {
    var settled = new RecordingSettlement();
    var clean = new Fixture(swapper: null, settlement: settled);
    clean.Add(_a, 1);
    var held = new RecordingSettlement();
    var refusing = new Fixture(swapper: null, settlement: held, coordinator: new StateBasedCoordinator(_b));
    refusing.Add(_a, 1);
    refusing.Add(_b, 2);

    var cleanResult = await clean.Rebuilder.RebuildInPlaceAsync(PERSPECTIVE);
    var refusingResult = await refusing.Rebuilder.RebuildInPlaceAsync(PERSPECTIVE);

    await Assert.That(cleanResult.Success).IsTrue();
    await Assert.That(settled.Calls).IsEquivalentTo([$"begin {PERSPECTIVE}: ", $"settle {PERSPECTIVE}: "]);
    await Assert.That(refusingResult.StreamsRefused).IsEqualTo(1);
    await Assert.That(held.Calls).IsEquivalentTo([$"begin {PERSPECTIVE}: "])
      .Because("in place, a refused stream's row is left in whatever form it was written");
  }

  [Test]
  public async Task Settlement_ARebuildOfNamedStreams_OrOneThatFails_SettlesNothingAsync() {
    var named = new RecordingSettlement();
    var namedFixture = new Fixture(new FakeSwapper(), settlement: named);
    namedFixture.Add(_a, 1);
    var failed = new RecordingSettlement();
    var failing = new Fixture(new FakeSwapper(), settlement: failed);
    failing.Add(_a, 1);
    failing.Runner.FailFor.Add(_a);

    _ = await namedFixture.Rebuilder.RebuildStreamsAsync(PERSPECTIVE, [_a]);
    _ = await namedFixture.Rebuilder.RebuildStreamsAsync(PERSPECTIVE, []);
    var failure = await failing.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(named.Calls).IsEmpty().Because("a rebuild of some streams rewrites only their rows, and of none, none");
    await Assert.That(failure.Success).IsFalse();
    await Assert.That(failed.Calls).IsEquivalentTo([$"begin {PERSPECTIVE}: "]);
  }

  [Test]
  public async Task Settlement_ThatFails_IsLogged_AndNeverFailsTheRebuildAsync() {
    var beginLogger = new FakeLogger<PerspectiveRebuilder>();
    var failsToBegin = new Fixture(new FakeSwapper(), logger: beginLogger, settlement: new RecordingSettlement { FailBegin = true });
    failsToBegin.Add(_a, 1);
    var settleLogger = new FakeLogger<PerspectiveRebuilder>();
    var failsToSettle = new Fixture(new FakeSwapper(), logger: settleLogger, settlement: new RecordingSettlement { FailSettle = true });
    failsToSettle.Add(_a, 1);

    var begun = await failsToBegin.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);
    var settled = await failsToSettle.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(begun.Success).IsTrue();
    await Assert.That(settled.Success).IsTrue();
    await Assert.That(beginLogger.Collector.GetSnapshot().Any(r => r.Level == LogLevel.Warning && r.Message.Contains(PERSPECTIVE)
      && r.Exception?.Message == "begin failed")).IsTrue();
    await Assert.That(settleLogger.Collector.GetSnapshot().Any(r => r.Level == LogLevel.Warning && r.Message.Contains(PERSPECTIVE)
      && r.Exception?.Message == "settle failed")).IsTrue();
  }

  [Test]
  public async Task Settlement_ThatHasNothingWaiting_IsNotCalledBackAsync() {
    var settlement = new RecordingSettlement { NothingWaiting = true };
    var fixture = new Fixture(new FakeSwapper(), settlement: settlement);
    fixture.Add(_a, 1);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(settlement.Calls).IsEquivalentTo([$"begin {PERSPECTIVE}: "]);
  }

  private sealed class RecordingSettlement : IPerspectiveRewriteSettlement {
    public List<string> Calls { get; } = [];
    public Func<string>? Observe { get; set; }
    public bool FailBegin { get; init; }
    public bool FailSettle { get; init; }
    public bool NothingWaiting { get; init; }

    public ValueTask<Func<CancellationToken, ValueTask>?> BeginAsync(string perspectiveName, CancellationToken cancellationToken) {
      Calls.Add($"begin {perspectiveName}: {Observe?.Invoke()}");
      if (FailBegin) {
        throw new InvalidOperationException("begin failed");
      }
      if (NothingWaiting) {
        return ValueTask.FromResult<Func<CancellationToken, ValueTask>?>(null);
      }
      return ValueTask.FromResult<Func<CancellationToken, ValueTask>?>(_ => {
        Calls.Add($"settle {perspectiveName}: {Observe?.Invoke()}");
        return FailSettle ? ValueTask.FromException(new InvalidOperationException("settle failed")) : ValueTask.CompletedTask;
      });
    }
  }

  private sealed class StateBasedCoordinator(Guid stateBased) : IWorkCoordinator {
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(s => s == stateBased)]);
  }
}
