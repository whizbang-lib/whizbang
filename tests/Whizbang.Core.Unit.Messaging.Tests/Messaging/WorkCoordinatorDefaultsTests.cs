// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Covers the default interface method bodies on <see cref="IWorkCoordinator"/>.
/// </summary>
/// <remarks>
/// IWorkCoordinator is a capability surface: a store provider implements the six
/// members it must, and inherits a safe no-op for every optional capability it does
/// not support. Those inherited defaults are only reachable through an implementation
/// that leaves them alone, so a Postgres or Dapper coordinator — which overrides
/// nearly all of them — never exercises one. Each test below pins the documented
/// fallback: an empty result, a zero count, or a completed task, never a throw, so a
/// provider missing a capability degrades rather than breaks the caller.
/// </remarks>
[Category("Core")]
[Category("Messaging")]
public class WorkCoordinatorDefaultsTests {

  /// <summary>
  /// Implements only the six abstract members so every optional capability keeps its
  /// inherited default. The abstract members throw, so a test that strays into one
  /// fails loudly instead of passing for the wrong reason.
  /// </summary>
  private class MinimalWorkCoordinator : IWorkCoordinator {
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
        Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task ReportPerspectiveCompletionAsync(
        PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task ReportPerspectiveFailureAsync(
        PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task StoreInboxMessagesAsync(
        InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
  }

  [Test]
  public async Task ReclassifyEventsEphemeralAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ReclassifyEventsEphemeralAsync([]);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task CountSourcedEventsForTypesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.CountSourcedEventsForTypesAsync([]);

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task GetTypeDefinitionsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetTypeDefinitionsAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task RegisterTypeDefinitionAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RegisterTypeDefinitionAsync("x", "x", "x", 0);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task GetStateBasedStreamIdsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetStateBasedStreamIdsAsync([]);

    await Assert.That(result).IsEmpty();
  }

  /// <summary>
  /// #2255: an engine that does not implement the mixed-stream members ignores no ephemeral type (every stream holding
  /// an ephemeral event stays refused, the safe direction) and syncs nothing.
  /// </summary>
  [Test]
  public async Task MixedStreamDefaults_IgnoreNothing_AndSyncNothingAsync() {
    var mixed = Guid.NewGuid();
    IWorkCoordinator coordinator = new StateBasedOnlyCoordinator(mixed);

    var stateBased = await coordinator.GetStateBasedStreamIdsAsync([mixed], ["Ns.Pinged, Contracts"]);
    var task = coordinator.SyncMixedStreamAllowancesAsync([new Whizbang.Core.Perspectives.MixedStreamPair("Ns.Pinged, Contracts", "Ns.Opened, Contracts")]);

    await Assert.That(stateBased).IsEquivalentTo([mixed])
      .Because("the default passes over nothing, so the stream is refused as it was before the allowance");
    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  private sealed class StateBasedOnlyCoordinator(Guid stateBased) : IWorkCoordinator {
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(s => s == stateBased)]);
  }

  [Test]
  public async Task SyncEphemeralTypeGraceAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.SyncEphemeralTypeGraceAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task SyncPerspectiveRetentionAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.SyncPerspectiveRetentionAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task GetEphemeralPairsNeedingSnapshotAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetEphemeralPairsNeedingSnapshotAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task AdvanceIntegrityCheckpointAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.AdvanceIntegrityCheckpointAsync();

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetCutsAwaitingSealAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetCutsAwaitingSealAsync(cap: 10);

    await Assert.That(result).IsSameReferenceAs(Whizbang.Core.Observability.CutsAwaitingSeal.NotReported)
      .Because("a store that cannot read the seal gate publishes no series rather than a zero");
  }

  [Test]
  public async Task CountReceivedFromOriginAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.CountReceivedFromOriginAsync(Guid.Empty, 0L, 0L);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetConsumedTypeRegistrationsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetConsumedTypeRegistrationsAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task RegisterConsumedTypesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RegisterConsumedTypesAsync([], false);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task MarkConsumedTypeBackfillRequestedAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.MarkConsumedTypeBackfillRequestedAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task SubscriptionBackfillMembers_WithoutProviderSupport_UseTheInertDefaultsAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var id = Guid.Parse("0b000000-0000-0000-0000-00000000000b");
    var now = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    await coordinator.EnqueueSubscriptionBackfillsAsync([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, "Contracts.A")]);
    await coordinator.MarkSubscriptionBackfillWindowRequestedAsync(id, 1, now, now.AddMinutes(1));
    await coordinator.WithdrawSubscriptionBackfillWindowRequestAsync(
      new SubscriptionBackfillCursor { BackfillId = id, OwnerServiceId = Guid.Empty, OwnerServiceName = string.Empty, EventType = "Contracts.A" }, 1);
    await coordinator.EndSubscriptionBackfillAsync(id, SubscriptionBackfillOutcome.Unanswered, now);

    await Assert.That(await coordinator.GetSubscriptionBackfillsAsync()).IsEmpty()
      .Because("an engine without the backfill table queues nothing, so it has nothing to walk");
    await Assert.That(await coordinator.RecordSubscriptionBackfillAnswerAsync(new BackfillWindowAnswer { BackfillId = id, Window = 1 }, now)).IsNull();
    await Assert.That(await coordinator.GetRedeliveryHeadCommitSequenceAsync(["Contracts.A"])).IsNull();
  }

  [Test]
  public async Task ComputeStreamDigestsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeStreamDigestsAsync(null, [], TimeSpan.Zero);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task ComputeTypeDigestsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeTypeDigestsAsync(null, [], TimeSpan.Zero);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task GetPerspectiveCoverageGapsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetPerspectiveCoverageGapsAsync(TimeSpan.Zero, 0);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetPerspectiveCoverageGapsAsync_ResumedWithoutProviderSupport_AsksFromTheStartAsync() {
    var first = new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "P", EventCount = 1 };
    IWorkCoordinator coordinator = new GapsFromTheStartCoordinator(first);

    var result = await coordinator.GetPerspectiveCoverageGapsAsync(TimeSpan.Zero, 5, first);

    await Assert.That(result).IsEquivalentTo([first])
      .Because("a provider that cannot resume answers from the start rather than not at all (#2719)");
  }

  [Test]
  public async Task GetPerspectiveCoverageGapsAsync_PagedWithoutProviderSupport_AsksTheResumedQueryAsync() {
    var first = new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "P", EventCount = 1 };
    IWorkCoordinator coordinator = new GapsFromTheStartCoordinator(first);

    var result = await coordinator.GetPerspectiveCoverageGapsAsync(TimeSpan.Zero, 5, first, 10);

    await Assert.That(result).IsEquivalentTo([first])
      .Because("a provider that cannot page the walk by streams answers the query it has rather than not at all (#3087)");
  }

  [Test]
  public async Task ReadCoverageWalkPageAsync_WithoutProviderSupport_AnswersTheWholeWalkAsItsLastPageAsync() {
    var first = new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "P", EventCount = 1 };
    IWorkCoordinator coordinator = new GapsFromTheStartCoordinator(first);

    var page = await coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(TimeSpan.Zero, 5, null, null, new CoverageWalkLimits()));

    await Assert.That(page.Gaps).IsEquivalentTo([first]);
    await Assert.That((page.Next, page.Refused)).IsEqualTo(((CoverageWalkPosition?)null, false))
      .Because("a provider with no statements of its own answers the walk it has, all of it (#3349)");
    await Assert.That(async () => await coordinator.ReadCoverageWalkPageAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task CoverageVerification_WithoutProviderSupport_IsNullAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(coordinator.CoverageVerification).IsNull().Because("the audit then walks the whole store, as before (#3496)");
  }

  /// <summary>A provider that implements only the unresumed coverage-gap query.</summary>
  private sealed class GapsFromTheStartCoordinator(PerspectiveCoverageGap gap) : MinimalWorkCoordinator, IWorkCoordinator {
    Task<IReadOnlyList<PerspectiveCoverageGap>> IWorkCoordinator.GetPerspectiveCoverageGapsAsync(
      TimeSpan settleWindow, int maxGaps, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>([gap]);
  }

  [Test]
  public async Task TryClaimIntegrityAuditCycleAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.TryClaimIntegrityAuditCycleAsync(TimeSpan.Zero);

    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task TryClaimTypeDefinitionReconcileAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.TryClaimTypeDefinitionReconcileAsync(TimeSpan.Zero);

    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task RecordOffloadClaimAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RecordOffloadClaimAsync("x", "x");

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task GetExpiredOffloadClaimsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetExpiredOffloadClaimsAsync(TimeSpan.Zero, 0);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task RemoveOffloadClaimsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RemoveOffloadClaimsAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task TryClaimOffloadSweepAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.TryClaimOffloadSweepAsync(TimeSpan.Zero);

    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task GetPerspectiveRowsAboutToReapAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetPerspectiveRowsAboutToReapAsync([], 0);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task HoldPerspectiveRowDestructionAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.HoldPerspectiveRowDestructionAsync([], default);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task ReleasePerspectiveRowHoldsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.ReleasePerspectiveRowHoldsAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task AcknowledgeRetentionEnforcementAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.AcknowledgeRetentionEnforcementAsync("x");

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task CountPerspectiveRetentionBacklogAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.CountPerspectiveRetentionBacklogAsync("x");

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task AdoptEnrolledPerspectiveRetentionAsync_WithoutProviderSupport_AdoptsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var adopted = await coordinator.AdoptEnrolledPerspectiveRetentionAsync();

    await Assert.That(adopted).IsEmpty()
      .Because("a provider without the adoption gate has nothing to adopt; the worker's loop stays silent");
  }

  [Test]
  public async Task RequeueRowEvictionsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RequeueRowEvictionsAsync([]);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task GetPerspectiveTableNamesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetPerspectiveTableNamesAsync([]);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetPerspectiveRowsByIdsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetPerspectiveRowsByIdsAsync("x", "x", []);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task CascadeDeletePerspectiveRowsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.CascadeDeletePerspectiveRowsAsync("x", []);

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task ReconcileFollowerPresenceAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ReconcileFollowerPresenceAsync("x", []);

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task GetOwnAuditedEventTypesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetOwnAuditedEventTypesAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetStreamDigestsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetStreamDigestsAsync(null, []);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetTypeDigestsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetTypeDigestsAsync(null, []);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task DrainRowEvictionJournalAsync_WithoutProviderSupport_DrainsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var drained = await coordinator.DrainRowEvictionJournalAsync();

    await Assert.That(drained).IsEmpty()
      .Because("a store with no row-eviction journal has nothing to cascade, so the maintenance cascade ends at once");
  }

  [Test]
  public async Task VerifyDigestTableAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.VerifyDigestTableAsync(TimeSpan.Zero);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task VerifyDigestTableSliceAsync_WithoutProviderSupport_IsACompletedPassWithNothingInItAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.VerifyDigestTableSliceAsync(
      new FullHistoryCompareRequest(TimeSpan.Zero, TimeSpan.FromDays(1), 100));

    await Assert.That(result.BucketsChecked).IsEqualTo(0);
    await Assert.That(result.TotalDrift).IsEqualTo(0);
    await Assert.That(result.StreamsChecked).IsEqualTo(0);
    await Assert.That(result.PassCompleted).IsTrue()
      .Because("a store with no compare has nothing left to walk, so each slice completes the pass and no cursor waits");
  }

  [Test]
  public async Task RewriteTableAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RewriteTableAsync("x");

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task RewriteTableWithResultAsync_WithoutProviderSupport_WrapsTheRatioAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(await coordinator.RewriteTableWithResultAsync("x")).IsEqualTo(new TableRewriteResult(null, 0));
  }

  [Test]
  public async Task TheDamagedIndexRepair_WithoutProviderSupport_FindsAndChangesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var index = new DamagedIndex("wh_x", "wh_x_key");

    await Assert.That(await coordinator.SqueezeTableAsync("wh_x", SqueezeLockTimeouts.Default)).IsNull();
    await Assert.That(await coordinator.GetDamagedIndexesAsync()).IsEmpty();
    await Assert.That(await coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).IsEqualTo(new QueueIndexRebuild(null));
    await Assert.That(await coordinator.GetDuplicatedStreamsAsync(index, Guid.Empty, 10)).IsEmpty();
    await Assert.That(await coordinator.RemoveDuplicateRowsAsync(index, Guid.Empty)).IsEqualTo(0);
  }

  [Test]
  public async Task ClearTableRewriteRequestAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.ClearTableRewriteRequestAsync("x");

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  /// <summary>#2301: without provider support, completing a rewrite clears its request and records nothing.</summary>
  [Test]
  public async Task CompleteTableRewriteAsync_WithoutProviderSupport_ClearsTheRequestAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.CompleteTableRewriteAsync(new TableRewriteOutcome("x", "PgSqueeze", TableRewriteReason.Bloat, 4.0, 1.0));

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
    await Assert.That(() => coordinator.CompleteTableRewriteAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task RequestTableRewriteAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RequestTableRewriteAsync("x");

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task GetTableRewriteQueueStatusAsync_WithoutProviderSupport_IsAnEmptyQueueAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var status = await coordinator.GetTableRewriteQueueStatusAsync();

    await Assert.That(status).IsEqualTo(new TableRewriteQueueStatus(0, 3.0, 0));
  }

  [Test]
  public async Task GetTableTotalBytesAsync_WithoutProviderSupport_MeasuresNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(await coordinator.GetTableTotalBytesAsync("wh_outbox")).IsNull();
  }

  [Test]
  public async Task MeasureTableBloatAsync_WithoutProviderSupport_MeasuresNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var ratio = await coordinator.MeasureTableBloatAsync("x", Whizbang.Core.Observability.BloatMeasurementMethod.Approx);

    await Assert.That(ratio).IsNull();
  }

  [Test]
  public async Task RequestMeasuredTableRewriteAsync_WithoutProviderSupport_RecordsThePlainRequestAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RequestMeasuredTableRewriteAsync(
      "x", new Whizbang.Core.Observability.BloatMeasurement(3.0, Whizbang.Core.Observability.BloatMeasurementMethod.Approx), 2.5);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task VacuumWorkTablesAsync_WithoutProviderSupport_VacuumsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var outcomes = await coordinator.VacuumWorkTablesAsync();

    await Assert.That(outcomes).IsEmpty();
  }

  /// <summary>A backend that does not survey its queue indexes offers none, drops none and rebuilds none (#1746).</summary>
  [Test]
  public async Task QueueIndexCalls_WithoutProviderSupport_SurveyDropAndRebuildNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(await coordinator.GetQueueIndexBloatAsync()).IsEmpty();
    await Assert.That(await coordinator.DropInvalidQueueIndexAsync("idx_x_ccnew")).IsFalse();
    await Assert.That(await coordinator.ReindexQueueIndexAsync("idx_x")).IsNull();
  }

  /// <summary>
  /// The bounded overloads (#2611) fall back to the unbounded calls on a backend that does not implement them: nothing
  /// dropped, nothing rebuilt, and never reported as given up.
  /// </summary>
  [Test]
  public async Task BoundedQueueIndexCalls_WithoutProviderSupport_DropAndRebuildNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var dropped = await coordinator.DropInvalidQueueIndexAsync("idx_x_ccnew", TimeSpan.FromSeconds(1));
    var rebuilt = await coordinator.RebuildQueueIndexAsync("idx_x", TimeSpan.FromSeconds(1));

    await Assert.That(dropped).IsFalse();
    await Assert.That(rebuilt.SizeAfterBytes).IsNull();
    await Assert.That(rebuilt.GaveUp).IsFalse();
    await Assert.That(rebuilt.Blockers).IsEmpty();
    await Assert.That(rebuilt.HiddenSessions).IsEqualTo(0);
  }

  [Test]
  public async Task RecordInstanceTransitionAsync_WithoutProviderSupport_RecordsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RecordInstanceTransitionAsync(new Whizbang.Core.Startup.InstanceTransition(
      Guid.Empty, Whizbang.Core.Startup.StartupStage.Running, "serving", Whizbang.Core.RunControl.LifecyclePhase.Running, null));

    await Assert.That(result).IsFalse()
      .Because("a coordinator with no instance rows records nothing, so the reporter holds the transition as unwritten");
  }

  [Test]
  public async Task ReadsCursorsInBatches_WithoutProviderSupport_IsFalseAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(coordinator.ReadsCursorsInBatches).IsFalse()
      .Because("the default batched cursor read returns nothing, which a batch must not take for 'no cursor' (#2246)");
  }

  [Test]
  public async Task RecordsInstanceTransitions_WithoutProviderSupport_IsFalseAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(coordinator.RecordsInstanceTransitions).IsFalse()
      .Because("a coordinator that keeps no instance rows has nothing to record, so the stage gate does not wait for a "
        + "record that can never come (#1636)");
  }

  [Test]
  public async Task RequestStandbyAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RequestStandbyAsync(Guid.Empty, "x");

    await Assert.That(result).IsFalse();
  }

  [Test]
  public async Task ClearStandbyRequestAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ClearStandbyRequestAsync(Guid.Empty);

    await Assert.That(result).IsFalse();
  }

  [Test]
  public async Task GetStandbyRequestAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetStandbyRequestAsync();

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task EvictInstanceAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.EvictInstanceAsync(Guid.Empty, Guid.Empty, "x");

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task IntegrityTryBeginReportBatchAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityTryBeginReportBatchAsync(Guid.Empty, [], default, TimeSpan.Zero);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegrityTryBeginRepairBatchAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityTryBeginRepairBatchAsync(Guid.Empty, [], default, TimeSpan.Zero, 0, 0);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegrityStampRepairWindowsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.IntegrityStampRepairWindowsAsync(Guid.Empty, [], 0L, 0L);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  /// <summary>
  /// #2861: an engine that keeps no window digest stamps the observations' keys as it always did, through its own
  /// stamp, so a ledger that cannot record the digest still records the window.
  /// </summary>
  [Test]
  public async Task IntegrityStampRepairWindowDigestsAsync_WithoutProviderSupport_StampsTheKeysAsync() {
    var coordinator = new StampRecordingCoordinator();
    var origin = Guid.NewGuid();
    var first = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", "Ns.Placed, Contracts", Guid.NewGuid());
    var second = new IntegrityRepairLedger.DivergenceKey(origin, null, "Ns.Placed, Contracts", Guid.NewGuid());

    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(
      origin, [new IntegrityReportObservation(first, 1, 2, 0, 0, true), new IntegrityReportObservation(second, 3, 4, 0, 0, true)],
      100, 300);

    await Assert.That(coordinator.Stamps).Count().IsEqualTo(1);
    await Assert.That(coordinator.Stamps[0].Origin).IsEqualTo(origin);
    await Assert.That(coordinator.Stamps[0].Keys).IsEquivalentTo([first, second]);
    await Assert.That((coordinator.Stamps[0].From, coordinator.Stamps[0].Until)).IsEqualTo((100L, 300L));
  }

  [Test]
  public async Task IntegrityForgetUndecidedWithinWindowAsync_WithoutProviderSupport_AnswersUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityForgetUndecidedWithinWindowAsync(Guid.Empty, 0, 10, []);

    await Assert.That(result).IsNull().Because("null tells the comparison to forget the keys as it did before");
  }

  [Test]
  public async Task IntegrityStampRepairWindowDigestsAsync_WithoutObservations_ThrowsAsync() {
    IWorkCoordinator coordinator = new StampRecordingCoordinator();

    await Assert.That(() => coordinator.IntegrityStampRepairWindowDigestsAsync(Guid.Empty, null!, 0, 0))
      .Throws<ArgumentNullException>();
  }

  private sealed class StampRecordingCoordinator : IWorkCoordinator {
    public List<(Guid Origin, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> Keys, long From, long Until)> Stamps { get; } = [];
    public Task IntegrityStampRepairWindowsAsync(
        Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, long windowFrom, long windowUntil,
        CancellationToken cancellationToken = default) {
      Stamps.Add((originServiceId, keys, windowFrom, windowUntil));
      return Task.CompletedTask;
    }
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  }

  [Test]
  public async Task IntegrityProbeRepairBacklogAsync_WithoutProviderSupport_AnswersUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityProbeRepairBacklogAsync(Guid.Empty, [], backlogCap: 10);

    await Assert.That(result).IsNull()
      .Because("null tells the drain admission to fall back to the per-comparison cap alone");
  }

  [Test]
  public async Task IntegrityMarkUnhealableBatchAsync_WithoutProviderSupport_AnswersUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityMarkUnhealableBatchAsync(Guid.Empty, [], DateTimeOffset.UnixEpoch);

    await Assert.That(result).IsNull()
      .Because("null means the provider cannot mark buckets, so the durable ledger marks none and repair keeps asking as before");
  }

  [Test]
  public async Task IntegrityWindowAwareAnswerAndMark_WithoutProviderSupport_AnswerAsTheWindowlessOnesAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      Guid.Empty, [], [], new RedeliveryAnswerWindow(1, 2), DateTimeOffset.UnixEpoch);
    var marked = await coordinator.IntegrityMarkUnhealableBatchAsync(
      Guid.Empty, [], new RedeliveryAnswerWindow(1, 2), [], DateTimeOffset.UnixEpoch);

    await Assert.That(answer).IsNull().Because("a store that cannot judge coverage answers as the window-less record (#2143)");
    await Assert.That(marked).IsNull();
  }

  [Test]
  public async Task AdoptRedeliveredOriginAsync_WithoutProviderSupport_AnswersUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.AdoptRedeliveredOriginAsync(Guid.Empty, null, [], []);

    await Assert.That(result).IsNull()
      .Because("null means presence is unknown, so the reconciler adopts nothing and marks no bucket unhealable");
  }

  [Test]
  public async Task ReconcileRedeliveredBundlesAsync_WithoutProviderSupport_AnswersUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ReconcileRedeliveredBundlesAsync([]);

    await Assert.That(result).IsNull()
      .Because("null tells the drain to reconcile each bundle on its own (#2099)");
  }

  [Test]
  public async Task IntegrityClaimRepairDrainAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityClaimRepairDrainAsync([], default, TimeSpan.Zero, 0, 0);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task IntegrityMarkHealedBatchAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityMarkHealedBatchAsync(Guid.Empty, []);

    await Assert.That(result).IsFalse();
  }

  [Test]
  public async Task IntegrityMarkHealedBatchWithAgesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityMarkHealedBatchWithAgesAsync(Guid.Empty, []);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegrityMarkTypesHealedWithAgesAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityMarkTypesHealedWithAgesAsync(Guid.Empty, []);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegrityTakeDrillCursorAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.IntegrityTakeDrillCursorAsync(Guid.Empty, 0);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegritySaveDrillCursorAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var save = coordinator.IntegritySaveDrillCursorAsync(Guid.Empty, 0, Guid.Empty, DateTimeOffset.MinValue);

    await Assert.That(save.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task IntegrityTakeDrillCursorAsync_ForTypes_WithoutProviderSupport_ReadsTheWindowsCursorAsync() {
    var kept = Guid.NewGuid();
    IWorkCoordinator coordinator = new WindowCursorCoordinator { Kept = kept };

    var result = await coordinator.IntegrityTakeDrillCursorAsync(Guid.Empty, 0, ["Contracts.TypeX"]);

    await Assert.That(result).IsEqualTo(kept)
      .Because("an engine without per-type cursors answers the window's cursor, as it did before #2966");
  }

  [Test]
  public async Task IntegritySaveDrillCursorAsync_ForTypes_WithoutProviderSupport_KeepsTheWindowsCursorAsync() {
    var coordinator = new WindowCursorCoordinator();
    var resume = Guid.NewGuid();

    await ((IWorkCoordinator)coordinator).IntegritySaveDrillCursorAsync(Guid.Empty, 0, ["Contracts.TypeX"], resume, DateTimeOffset.MinValue);

    await Assert.That(coordinator.Kept).IsEqualTo(resume);
  }

  /// <summary>#2966: an engine that keeps only the window's drill cursor.</summary>
  private sealed class WindowCursorCoordinator : MinimalWorkCoordinator, IWorkCoordinator {
    public Guid? Kept { get; set; }

    Task<Guid?> IWorkCoordinator.IntegrityTakeDrillCursorAsync(Guid originServiceId, long windowSince, CancellationToken cancellationToken) =>
      Task.FromResult(Kept);

    Task IWorkCoordinator.IntegritySaveDrillCursorAsync(
        Guid originServiceId, long windowSince, Guid resumeAfterStreamId, DateTimeOffset now, CancellationToken cancellationToken) {
      Kept = resumeAfterStreamId;
      return Task.CompletedTask;
    }
  }

  [Test]
  public async Task GetIntegrityLedgerSummaryAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegrityLedgerSummaryAsync(0);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task GetIntegrityLedgerBacklogAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegrityLedgerBacklogAsync(0);

    await Assert.That(result.Reported).IsFalse()
      .Because("an engine with no ledger has no backlog to report, and a zero would read as a healed service");
  }

  [Test]
  public async Task GetIntegrityHealthAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegrityHealthAsync(8);

    await Assert.That(result.Reported).IsFalse()
      .Because("#3164: an engine with no ledger has no health to report, and an empty reading would read as a healthy service");
  }

  [Test]
  public async Task IntegrityRecordSealStopAsync_WithoutProviderSupport_IsANoOpAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.IntegrityRecordSealStopAsync(Guid.Empty, "sealed_epoch", 1, 2, DateTimeOffset.UnixEpoch);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task IntegrityRecordAnswerChunkAsync_WithoutProviderSupport_NeverCompletesAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var recorded = await coordinator.IntegrityRecordAnswerChunkAsync(Guid.Empty, Guid.Empty, 1, 2, 0, 10, DateTimeOffset.UnixEpoch);

    await Assert.That(recorded).IsEqualTo(new IntegrityAnswerChunkRecorded(false, false))
      .Because("an engine with no store never certifies a window from several chunks, as before #3293");
  }

  [Test]
  public async Task IntegrityRecordHealthFactAsync_WithoutProviderSupport_IsANoOpAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, "coverage_gap_streams", 3, DateTimeOffset.UnixEpoch);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task IntegrityRecordTraceAsync_WithoutProviderSupport_IsANoOpAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.IntegrityRecordTraceAsync(Guid.Empty, [], default);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task GetIntegritySealReadingAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegritySealReadingAsync(TimeSpan.FromDays(30), TimeSpan.FromDays(7), DateTimeOffset.UnixEpoch);

    await Assert.That(result.Reported).IsFalse()
      .Because("an engine with no epochs has no seal to report, and a zero frontier would read as nothing sealed");
    await Assert.That(result.Lanes).IsEmpty();
  }

  [Test]
  public async Task IntegrityRecordOriginCheckpointAsync_WithoutProviderSupport_KeepsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.IntegrityRecordOriginCheckpointAsync(Guid.Empty, "origin", null, DateTimeOffset.UnixEpoch, 10);
    await task;

    await Assert.That(task.IsCompletedSuccessfully).IsTrue()
      .Because("an engine with no store keeps no checkpoint, and says so by doing nothing");
  }

  [Test]
  public async Task IntegrityAddLedgerTallyAsync_WithoutProviderSupport_WritesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var written = await coordinator.IntegrityAddLedgerTallyAsync(DateTimeOffset.UnixEpoch, 1, 1, DateTimeOffset.UnixEpoch);

    await Assert.That(written).IsFalse().Because("an engine with no ledger keeps no tally, and the caller keeps its counts");
  }

  /// <summary>
  /// #3087: on an engine without the epoch substrate the cycle's first closure answers the -1 sentinel, which closes
  /// nothing and ends the cycle's closures; the heal has nothing to drain either. The cycle reports zero, never the
  /// sentinel, so a host counting sealed epochs counts none.
  /// </summary>
  [Test]
  public async Task DigestEpochClosureCycle_WithoutProviderSupport_ClosesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var closed = await coordinator.CloseDigestEpochCycleAsync(60, 64, epochWidth: null);

    await Assert.That(closed).IsEqualTo(0);
    await Assert.That(await coordinator.HealQueuedDigestEpochsAsync()).IsEqualTo(-1)
      .Because("no substrate is no heal, and a zero would read as an empty queue");
  }

  /// <summary>
  /// #3219: an engine without the sealed-epoch refold queue reports no drain, so its gauges report no series rather than
  /// an empty queue.
  /// </summary>
  [Test]
  public async Task DrainSealedEpochRefoldsAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var drain = await coordinator.DrainSealedEpochRefoldsAsync(64, TimeSpan.FromMinutes(20));

    await Assert.That(drain).IsSameReferenceAs(SealedEpochRefoldDrain.NotReported);
    await Assert.That(drain.Reported).IsFalse();
  }

  [Test]
  public async Task GetIntegrityLedgerTallyAsync_WithoutProviderSupport_ReportsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var tally = await coordinator.GetIntegrityLedgerTallyAsync(DateTimeOffset.UnixEpoch);

    await Assert.That(tally).IsNull().Because("no tally is no reading, and a zero would read as no progress");
  }

  [Test]
  public async Task IntegrityPairHalts_WithoutProviderSupport_KeepNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var halt = new IntegrityPairHaltRecord("peer-svc", IntegrityPairSide.Origin, Whizbang.Rules.RulePairHaltReason.NoFingerprint,
      [], 1, 1, "local", null, null, null, DateTimeOffset.UnixEpoch, null);

    var loaded = await coordinator.IntegrityLoadPairHaltsAsync();
    var kept = await coordinator.IntegrityRecordPairHaltAsync(halt);
    await coordinator.IntegrityRecordPairHaltAlertAsync("peer-svc", IntegrityPairSide.Origin, DateTimeOffset.UnixEpoch);
    await coordinator.IntegrityRecordPairResumedAsync("peer-svc", IntegrityPairSide.Origin, DateTimeOffset.UnixEpoch);

    await Assert.That(loaded).IsNull().Because("#2377: an engine without the table keeps no halts, so the guard keeps them in memory");
    await Assert.That(kept).IsNull();
  }

  [Test]
  public async Task GetIntegritySettledMaxAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegritySettledMaxAsync(null, TimeSpan.Zero);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task ComputeTypeDigestsWindowedAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeTypeDigestsWindowedAsync(null, [], 0L, null, TimeSpan.Zero);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task IntegrityClaimLedgerRecheckAsync_WithoutProviderSupport_ClaimsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var claimed = await coordinator.IntegrityClaimLedgerRecheckAsync([Guid.NewGuid()], DateTimeOffset.MinValue, DateTimeOffset.MinValue, 10, default);

    await Assert.That(claimed).IsEmpty().Because("#2115: an engine without the ledger has nothing to re-check");
  }

  [Test]
  public async Task IntegrityClaimLedgerRecheckAsync_WithAnAnswerWait_WithoutProviderSupport_ClaimsAsTheOlderOverloadDoesAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var claimed = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [Guid.NewGuid()], DateTimeOffset.MinValue, DateTimeOffset.MinValue, DateTimeOffset.MinValue, 10, default);

    await Assert.That(claimed).IsEmpty()
      .Because("#2903: a driver that does not know the answer wait claims as its older overload does, here nothing");
  }

  [Test]
  public async Task IntegrityForgetNonOwnerLedgerRowsAsync_WithoutProviderSupport_ForgetsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var forgotten = await coordinator.IntegrityForgetNonOwnerLedgerRowsAsync((_, _, _) => true);

    await Assert.That(forgotten).IsEqualTo(0).Because("#2185: an engine without the ledger has no row to forget");
  }

  [Test]
  public async Task IntegrityCountAnswerPendingAsync_WithoutProviderSupport_CountsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var pending = await coordinator.IntegrityCountAnswerPendingAsync(DateTimeOffset.MinValue, 500);

    await Assert.That(pending).IsEqualTo(0).Because("#2184: an engine without the ledger has no answer outstanding");
  }

  [Test]
  public async Task IntegritySurplusCandidatesAsync_WithoutProviderSupport_NamesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var key = new IntegrityRepairLedger.DivergenceKey(Guid.Empty, null, "Contracts.A", Guid.Empty);

    var candidates = await coordinator.IntegritySurplusCandidatesAsync(Guid.Empty, [key], 10);

    await Assert.That(candidates).IsEmpty().Because("#2657: an engine without the ledger has no surplus to name");
  }

  [Test]
  public async Task IntegrityHeldAsReceivedFromAsync_WithoutProviderSupport_NamesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var held = await coordinator.IntegrityHeldAsReceivedFromAsync(Guid.Empty, [Guid.Empty]);

    await Assert.That(held).IsEmpty().Because("#2657: an engine that cannot look up a received event proves nothing");
  }

  /// <summary>Records the mark without a walk request, so the walk overload's default is seen to reach it (#2664).</summary>
  private sealed class MarkRecordingCoordinator : MinimalWorkCoordinator, IWorkCoordinator {
    public List<(long? From, long? Until, DateTimeOffset Now, TimeSpan Timeout)> Marks { get; } = [];

    public Task<int> IntegrityMarkAnswerPendingAsync(
        Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, long? windowFrom, long? windowUntil,
        DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken = default) {
      Marks.Add((windowFrom, windowUntil, now, timeout));
      return Task.FromResult(keys.Count);
    }
  }

  [Test]
  public async Task IntegrityMarkAnswerPendingAsync_WithAWalkRequest_WithoutProviderSupport_MarksAsTheOverloadWithoutItAsync() {
    var recording = new MarkRecordingCoordinator();
    IWorkCoordinator coordinator = recording;
    var key = new IntegrityRepairLedger.DivergenceKey(Guid.Empty, null, "Contracts.A", Guid.Empty);
    var now = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    var marked = await coordinator.IntegrityMarkAnswerPendingAsync(Guid.Empty, [key], 4, 9, Guid.NewGuid(), now, TimeSpan.FromMinutes(3));

    await Assert.That(marked).IsEqualTo(1).Because("#2664: an engine that keeps no walk still records the wait");
    await Assert.That(recording.Marks).IsEquivalentTo([((long?)4, (long?)9, now, TimeSpan.FromMinutes(3))]);
  }

  [Test]
  public async Task IntegrityRecordTypeLaneWalkAsync_WithoutProviderSupport_TakesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var taken = await coordinator.IntegrityRecordTypeLaneWalkAsync(
      new BackfillWindowAnswer { BackfillId = Guid.NewGuid(), Window = 1, HasMore = true, StoppedAtCommitSequence = 5 },
      DateTimeOffset.UnixEpoch);

    await Assert.That(taken).IsFalse().Because("#2664: an engine that keeps no walk takes no walk answer");
  }

  [Test]
  public async Task IntegrityRestoreProvenWrittenHereAsync_WithoutProviderSupport_MovesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var moved = await coordinator.IntegrityRestoreProvenWrittenHereAsync(Guid.Empty, [Guid.Empty]);

    await Assert.That(moved).IsEqualTo(0).Because("#2657: an engine without the restore moves nothing");
  }

  [Test]
  public async Task IntegrityWithdrawAnswerPendingAsync_WithoutProviderSupport_WithdrawsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var key = new IntegrityRepairLedger.DivergenceKey(Guid.Empty, null, "Contracts.A", Guid.Empty);

    var withdrawn = await coordinator.IntegrityWithdrawAnswerPendingAsync(Guid.Empty, [key], DateTimeOffset.MinValue, TimeSpan.FromMinutes(1));

    await Assert.That(withdrawn).IsEqualTo(0).Because("#2223: an engine without the ledger recorded no answer to withdraw");
  }

  [Test]
  public async Task ComputeStreamDigestsWindowedAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeStreamDigestsWindowedAsync(null, [], 0L, null, null, 0, TimeSpan.Zero);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task ComputeStreamDigestsForChunkAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeStreamDigestsForChunkAsync(Guid.Empty, [], null, null, TimeSpan.Zero);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task ComputeUnsequencedReceivedDigestsAsync_WithoutProviderSupport_HoldsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ComputeUnsequencedReceivedDigestsAsync(Guid.Empty, ["Contracts.T"], null, TimeSpan.Zero);

    await Assert.That(result).IsEmpty()
      .Because("a store that cannot tell holds no sequence-less events as far as a comparison knows, and compares as before");
  }

  [Test]
  public async Task ArchivedHistoryInWindows_WithoutProviderSupport_IsNeitherCountedNorAskedForAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(coordinator.CountsArchivedHistoryInWindows).IsFalse()
      .Because("a store that cannot count its archived history never asks an origin to count its own (#3034)");
    await Assert.That(await coordinator.ComputeStreamDigestsWindowedCountingArchivedAsync(null, 0, 10, null, 10, TimeSpan.Zero)).IsNull();
    await Assert.That(await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(Guid.Empty, [], 0, 10, TimeSpan.Zero)).IsNull();
    await Assert.That(await coordinator.ComputeStreamDigestsWindowedForStreamsCountingArchivedAsync(null, 0, 10, [Guid.Empty], TimeSpan.Zero))
      .IsNull().Because("a named ask of archived history is answered from live history alone, without echoing the ask");
  }

  [Test]
  public async Task IntegrityMarkPurgedStreamsUnhealableAsync_WithoutProviderSupport_MarksNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var marked = await coordinator.IntegrityMarkPurgedStreamsUnhealableAsync(Guid.Empty, [Guid.Empty], DateTimeOffset.UnixEpoch);

    await Assert.That(marked).IsEmpty()
      .Because("an engine without a durable ledger records no loss, so nothing is reported and repair keeps asking (#3052)");
  }

  [Test]
  public async Task IntegrityBucketsWithUnknownExclusionsAsync_WithoutProviderSupport_NamesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var buckets = await coordinator.IntegrityBucketsWithUnknownExclusionsAsync(Guid.Empty,
      [new StreamDigest { EventType = "Contracts.T", StreamId = Guid.Empty, DigestLo = 1, DigestHi = 1, EventCount = 1 }]);

    await Assert.That(buckets).IsEmpty()
      .Because("a store that cannot tell names no bucket, so none is sent to the search for its excluded events (#3321)");
  }

  [Test]
  public async Task ComputeCarriedUnplacedDigestsAsync_WithoutProviderSupport_ReturnsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var folds = await coordinator.ComputeCarriedUnplacedDigestsAsync(Guid.Empty, ["Contracts.T"], TimeSpan.Zero);

    await Assert.That(folds).IsEmpty()
      .Because("a store that cannot tell carries nothing a comparison knows of, so no bucket is sent to the search for it (#3265)");
  }

  [Test]
  public async Task IntegrityPlaceHeldSubsetsInWindowAsync_WithoutProviderSupport_PlacesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var outcomes = await coordinator.IntegrityPlaceHeldSubsetsInWindowAsync(
      Guid.Empty, 0, 10, [new StreamDigest { EventType = "Contracts.T", StreamId = Guid.Empty, DigestLo = 1, DigestHi = 2, EventCount = 1 }],
      3, TimeSpan.Zero, 24, 4096, 100_000);

    await Assert.That(outcomes).IsEmpty()
      .Because("a store that cannot search leaves the bucket a mismatch: nothing is placed without the proof (#3071, #3075)");
  }

  [Test]
  public async Task IntegrityRecordSurplusAsync_WithoutProviderSupport_RecordsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var outcomes = await coordinator.IntegrityRecordSurplusAsync(Guid.Empty, 0, 10, [new SurplusBucket(null, "Contracts.T", 1, 3)], 5_000);

    await Assert.That(outcomes).IsEmpty()
      .Because("a store that cannot record a surplus asks the origin about nothing, and nothing is reported (#3266)");
  }

  [Test]
  public async Task IntegrityPlaceHeldInWindowAsync_WithoutProviderSupport_PlacesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var placed = await coordinator.IntegrityPlaceHeldInWindowAsync(
      Guid.Empty, 0, 10, [new StreamDigest { EventType = "Contracts.T", StreamId = Guid.Empty, DigestLo = 1, DigestHi = 2, EventCount = 1 }], 3, TimeSpan.Zero);

    await Assert.That(placed).IsEqualTo(0)
      .Because("a store that cannot place leaves a window held events complete unsealed: the seal never passes them (#3014)");
  }

  [Test]
  public async Task IntegrityRecordMissingEventsAsync_WithoutProviderSupport_RecordsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(async () => await coordinator.IntegrityRecordMissingEventsAsync(Guid.Empty, [], [])).ThrowsNothing()
      .Because("an engine that cannot record the named event has the drain sync the stream whole, as before");
  }

  [Test]
  public async Task GetIntegritySealAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegritySealAsync(Guid.Empty);

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task GetIntegrityAnnouncedHeadAsync_WithoutProviderSupport_KnowsNoHeadAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegrityAnnouncedHeadAsync(Guid.Empty);

    await Assert.That(result).IsNull().Because("a store that records no checkpoints knows of no announced history");
  }

  [Test]
  public async Task IntegrityLowestUnresolvedDiscrepancyAsync_WithoutProviderSupport_NamesNoGapAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var floor = await coordinator.IntegrityLowestUnresolvedDiscrepancyAsync(Guid.Empty, 8);

    await Assert.That(floor).IsNull()
      .Because("an engine without a repair ledger names no gap, so the seal stays where a window that did not match left it");
  }

  [Test]
  public async Task IntegrityResolveDoubleCountedSlot_WithoutProviderSupport_ChangesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var resolved = await coordinator.IntegrityResolveDoubleCountedSlotAsync(Guid.Empty, null, "T", Guid.Empty, 1, 2, DateTimeOffset.UnixEpoch);

    await Assert.That(resolved).IsFalse().Because("an engine without a store recognizes nothing, and the bucket is reported as before");
  }

  [Test]
  public async Task IntegritySealPin_WithoutProviderSupport_KeepsNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await coordinator.IntegrityRecordSealPinAsync(Guid.Empty, new IntegritySealPin(5, 1, 2, 3, 0, 0, 0, DateTimeOffset.UnixEpoch));
    var pin = await coordinator.IntegrityGetSealPinAsync(Guid.Empty);

    await Assert.That(pin).IsNull()
      .Because("an engine that keeps no pin narrows a window that did not match from the seal on every audit, as before");
  }

  [Test]
  public async Task IntegrityHealTypeLanesThroughAsync_WithoutProviderSupport_HealsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var ages = await coordinator.IntegrityHealTypeLanesThroughAsync(Guid.Empty, 300);

    await Assert.That(ages).IsNull().Because("an engine without a repair ledger has no type lane to forget");
  }

  [Test]
  public async Task IntegrityHealStreamRowsThroughAsync_WithoutProviderSupport_HealsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var ages = await coordinator.IntegrityHealStreamRowsThroughAsync(Guid.Empty, 300);

    await Assert.That(ages).IsNull().Because("an engine without a repair ledger has no per-stream row to forget");
  }

  [Test]
  public async Task IntegrityHealTypesAbsentOnBothSidesAsync_WithoutProviderSupport_HealsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var ages = await coordinator.IntegrityHealTypesAbsentOnBothSidesAsync(Guid.Empty, ["T"]);

    await Assert.That(ages).IsNull().Because("an engine without a repair ledger has no type lane to forget");
  }

  [Test]
  public async Task ComputeCutPrefixDigestsAsync_WithoutProviderSupport_LeavesNothingOutAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var prefix = await coordinator.ComputeCutPrefixDigestsAsync(Guid.Empty, [new StreamCutFloor(Guid.Empty, 5)], 0, 10, TimeSpan.Zero);

    await Assert.That(prefix).IsNull().Because("an engine that cannot fold the prefix leaves the surplus visible");
  }

  [Test]
  public async Task IntegrityUncarriedCutFloorsAsync_WithoutProviderSupport_AnnouncesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var floors = await coordinator.IntegrityUncarriedCutFloorsAsync(null, 10);

    await Assert.That(floors).IsEmpty().Because("an engine that records no cut announces none");
  }

  [Test]
  public async Task StreamStartMethods_WithoutProviderSupport_AskAnswerAndSettleNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var asked = await coordinator.IntegrityClaimStreamStartQuestionsAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, TimeSpan.FromDays(7), 500);
    var answered = await coordinator.IntegrityStreamStartsAsync([Guid.NewGuid()]);
    var settled = await coordinator.IntegritySettleStreamStartsAsync(Guid.NewGuid(), Guid.NewGuid(), null, DateTimeOffset.UnixEpoch);

    await Assert.That(asked).IsEmpty().Because("an engine that keeps no start records has no question to ask");
    await Assert.That(answered).IsEmpty().Because("an engine that cannot tell answers nothing, and its asker never guesses");
    await Assert.That(settled).IsEmpty();
  }

  [Test]
  public async Task SettledIdentityDifferences_WithoutProviderSupport_RecordNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var recorded = await coordinator.IntegrityRecordSettledIdentityDifferencesAsync(Guid.Empty, [], [], 0, 10, DateTimeOffset.UnixEpoch);

    await Assert.That(recorded).IsEmpty().Because("an engine without a durable ledger records nothing, and drills as before");
  }

  [Test]
  public async Task UncomparableStreams_WithoutProviderSupport_NameRecordAndExplainNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var named = await coordinator.IntegrityUnplaceableArchivedStreamsAsync([Guid.Empty]);
    var recorded = await coordinator.IntegrityRecordUncomparableStreamsAsync(Guid.Empty, [], [], 0, 10, DateTimeOffset.UnixEpoch);
    var explained = await coordinator.IntegrityWindowMismatchIsUncomparableAsync(Guid.Empty, null, "T", 0, 10, 1, 1, 1);

    await Assert.That(named).IsEmpty().Because("an engine whose archive keeps every event's place names no stream it cannot compare");
    await Assert.That(recorded).IsEmpty().Because("an engine without a durable ledger records nothing");
    await Assert.That(explained).IsFalse().Because("an engine that records nothing explains no mismatch, so the window is drilled as before");
  }

  [Test]
  public async Task IntegrityRequesterLaneDigestsAsync_WithoutProviderSupport_NamesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var buckets = await coordinator.IntegrityRequesterLaneDigestsAsync(Guid.NewGuid(), null, [Guid.NewGuid()]);

    await Assert.That(buckets).IsEmpty().Because("an engine that keeps no digest buckets proves nothing by them");
  }

  [Test]
  public async Task ComputeStreamDigestsSettledAsync_WithoutProviderSupport_ReportsNoCutoffAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var settled = await coordinator.ComputeStreamDigestsSettledAsync(null, null, TimeSpan.FromMinutes(60));

    await Assert.That(settled.SettledBefore.HasValue).IsFalse()
      .Because("an engine that reads no cutoff reports none, and the asker compares as before");
    await Assert.That(settled.Digests).IsEquivalentTo(await coordinator.ComputeStreamDigestsAsync(null, null, TimeSpan.FromMinutes(60)));
  }

  [Test]
  public async Task ComputeStreamDigestsForChunkSettledBeforeAsync_WithoutProviderSupport_IsUnsupportedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var fold = await coordinator.ComputeStreamDigestsForChunkSettledBeforeAsync(
      Guid.NewGuid(), [Guid.NewGuid()], new DateTimeOffset(2026, 12, 8, 3, 3, 6, TimeSpan.Zero));

    await Assert.That(fold).IsNull().Because("the asker falls back to its own settle window");
  }

  [Test]
  public async Task IntegrityOwnEventIdsAsync_WithoutProviderSupport_NamesNoneAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var own = await coordinator.IntegrityOwnEventIdsAsync([]);

    await Assert.That(own).IsEmpty();
  }

  [Test]
  public async Task IntegrityRestoreWrittenHereByLaneAsync_WithoutProviderSupport_MovesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var moved = await coordinator.IntegrityRestoreWrittenHereByLaneAsync(Guid.NewGuid(), [], []);

    await Assert.That(moved).IsEqualTo(0);
  }

  [Test]
  public async Task GetIntegrityEpochGridAsync_WithoutProviderSupport_IsNullAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var grid = await coordinator.GetIntegrityEpochGridAsync();

    await Assert.That(grid).IsNull().Because("an engine that keeps no epochs answers every window as asked");
  }

  [Test]
  public async Task IntegrityHealBucketsAbsentOnBothSidesAsync_WithoutProviderSupport_HealsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var ages = await coordinator.IntegrityHealBucketsAbsentOnBothSidesAsync(Guid.Empty, ["T"], 0, 300, []);

    await Assert.That(ages).IsNull().Because("an engine without a repair ledger has no bucket to forget");
  }

  [Test]
  public async Task AdvanceIntegritySealAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.AdvanceIntegritySealAsync(Guid.Empty, 0L);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task IntegrityKeepVerifiedRangeAsync_WithoutProviderSupport_KeepsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(async () => await coordinator.IntegrityKeepVerifiedRangeAsync(Guid.Empty, 1, 10, 20)).ThrowsNothing()
      .Because("#3051: an engine without the seal store keeps nothing, and its walks ask from the seal as before");
  }

  [Test]
  [Arguments(10L, 0L, 10L)]
  [Arguments(10L, 30L, 30L)]
  public async Task IntegrityWalkFromAsync_WithoutProviderSupport_GoesOnFromTheLaterOfTheWindowsEndAndTheSealAsync(
      long from, long seal, long expected) {
    IWorkCoordinator coordinator = new SealOnlyCoordinator(seal);

    await Assert.That(await coordinator.IntegrityWalkFromAsync(Guid.Empty, from)).IsEqualTo(expected)
      .Because("#3051: without the seal store's cursor and kept ranges, a walk goes on as it always did");
  }

  /// <summary>#3051: an engine that reads a seal and nothing else.</summary>
  private sealed class SealOnlyCoordinator(long seal) : MinimalWorkCoordinator, IWorkCoordinator {
    Task<long> IWorkCoordinator.GetIntegritySealAsync(Guid originServiceId, CancellationToken cancellationToken) =>
      Task.FromResult(seal);
  }

  [Test]
  public async Task IntegrityRecordWalkStoppedAsync_WithoutProviderSupport_RecordsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(async () => await coordinator.IntegrityRecordWalkStoppedAsync(Guid.Empty, 40)).ThrowsNothing();
  }

  [Test]
  public async Task VerifyDigestEpochsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.VerifyDigestEpochsAsync(TimeSpan.Zero, 0);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task RecheckDigestEpochsAsync_WithoutProviderSupport_ChecksNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RecheckDigestEpochsAsync(new SealRecheckRequest(
      TimeSpan.Zero, 1, TimeSpan.FromDays(30), TimeSpan.FromDays(7), Refold: true));

    await Assert.That(result).IsEqualTo(new EpochVerificationResult(0, 0))
      .Because("#2353: an engine without the epoch substrate re-checks nothing and finds no drift");
  }

  [Test]
  public async Task GetIntegrityOriginGenerationAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetIntegrityOriginGenerationAsync();

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task EnsureIntegritySealGenerationAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.EnsureIntegritySealGenerationAsync(Guid.Empty, 0L);

    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task EnsureIntegritySealGenerationAsync_WithARewrite_WithoutProviderSupport_FallsBackToTheGenerationOnlyGuardAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.EnsureIntegritySealGenerationAsync(Guid.Empty, 3L, new IntegrityHistoryRewrite(2, 10));

    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task GetIntegritySealGenerationAsync_WithoutProviderSupport_IsUnknownAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(await coordinator.GetIntegritySealGenerationAsync(Guid.Empty)).IsNull();
  }

  [Test]
  public async Task GetIntegrityHistoryRewriteAsync_WithoutProviderSupport_VouchesForNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await Assert.That(await coordinator.GetIntegrityHistoryRewriteAsync(0L)).IsNull();
  }

  [Test]
  public async Task TruncateStreamPrefixAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.TruncateStreamPrefixAsync(Guid.Empty, 0L, false);

    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task GetStreamTruncateTargetsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetStreamTruncateTargetsAsync(Guid.Empty, 0L);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetArchivedEventsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetArchivedEventsAsync(Guid.Empty);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task GetEventVersionAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetEventVersionAsync(Guid.Empty);

    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetEphemeralBodiesAboutToReapAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetEphemeralBodiesAboutToReapAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task HoldEphemeralDestructionAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.HoldEphemeralDestructionAsync([], default);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task GetPendingCoalesceGroupStatsAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.GetPendingCoalesceGroupStatsAsync();

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task FetchPendingCoalesceAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.FetchPendingCoalesceAsync("x", 0);

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task CompleteCoalesceFoldAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.CompleteCoalesceFoldAsync([], [], 0);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task ReleaseMaturedCoalesceAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.ReleaseMaturedCoalesceAsync("x");

    await Assert.That(result).IsEqualTo(0);
  }

  [Test]
  public async Task DropExhaustedInboxRowsAsync_WithoutProviderSupport_DropsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.DropExhaustedInboxRowsAsync([Guid.NewGuid()], maxAttempts: 10);

    await Assert.That(result).IsEqualTo(0);
  }

  // --- Defaults whose parameters need a real instance ------------------------

  [Test]
  public async Task RecordDefinitionLineageAsync_WithoutProviderSupport_UsesInheritedDefaultAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var task = coordinator.RecordDefinitionLineageAsync(
        fromDefinitionId: 1,
        toDefinitionId: 2,
        DefinitionRelationship.SchemaUpgradedTo,
        migrationRef: null);

    await Assert.That(task.IsCompletedSuccessfully).IsTrue();
    await task;
  }

  [Test]
  public async Task SelectRedeliveryEventsAsync_WithoutProviderSupport_ReturnsNoEventsAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest());

    await Assert.That(result).IsEmpty();
  }

  [Test]
  public async Task RecordPerspectiveRowDestructionFailureAsync_WithoutProviderSupport_ReportsExhaustedAsync() {
    // The default returns int.MaxValue, not zero: a provider that cannot record the
    // failure reports the retry budget as spent so the caller stops retrying rather
    // than looping forever against a store that will never persist the attempt.
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RecordPerspectiveRowDestructionFailureAsync(
        [new Whizbang.Core.Lifecycle.PerspectiveRowRef("orders", Guid.Empty)],
        TimeSpan.Zero,
        maxRetries: 3,
        Whizbang.Core.Lifecycle.OnDestroyFailure.RetryThenForcedDelete);

    await Assert.That(result).IsEqualTo(int.MaxValue);
  }

  [Test]
  public async Task RecordDestructionFailureAsync_WithoutProviderSupport_ReportsExhaustedAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var result = await coordinator.RecordDestructionFailureAsync(
        [Guid.Empty],
        retryHoldUntil: default,
        maxRetries: 3,
        Whizbang.Core.Lifecycle.OnDestroyFailure.RetryThenForcedDelete);

    await Assert.That(result).IsEqualTo(int.MaxValue);
  }

  [Test]
  public async Task ImportBrokerDeadLetterAsync_WithoutProviderSupport_RefusesLoudlyAsync() {
    // The one capability whose default throws instead of degrading quietly. Returning
    // false here would read as "nothing to import" and let the caller move on, while
    // the message is still sitting on the broker DLQ — so it refuses instead.
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var import = new Whizbang.Core.Transports.BrokerDeadLetterImport(
        MessageId: Guid.Empty,
        StreamId: null,
        MessageType: null,
        Destination: "orders",
        EnvelopeJson: "{}",
        BrokerReason: null,
        BrokerDescription: null,
        EnqueuedAt: null,
        DeliveryCount: null);

    await Assert.That(async () => await coordinator.ImportBrokerDeadLetterAsync(import))
        .ThrowsExactly<NotSupportedException>();
  }

  [Test]
  public async Task CutGatesConsumerSealsAndCarriedDetail_WithoutProviderSupport_DoNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    await coordinator.SetCutGatesAsync(waitForSeal: true, waitForConsumers: true);
    await coordinator.RecordConsumerSealAsync("consumer-a", 7);
    var cleared = await coordinator.RollOffCarriedDetailAsync(TimeSpan.FromDays(14), 100);

    await Assert.That(cleared).IsEqualTo(0)
      .Because("#2363: an engine whose cuts carry no digest has no gate to write, no seal to record and no detail to clear");
  }

  [Test]
  public async Task IntegrityStoredDigestsMatchAsync_WithoutProviderSupport_ProvesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var matched = await coordinator.IntegrityStoredDigestsMatchAsync(Guid.Empty, []);

    await Assert.That(matched).IsNull()
      .Because("#2722: an engine with no stored digests proves no archived stream whole, so no repair record is healed");
  }

  [Test]
  public async Task ComputeStreamDigestsWindowedForStreamsAsync_WithoutProviderSupport_CannotFoldAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var folded = await coordinator.ComputeStreamDigestsWindowedForStreamsAsync(null, 0, 1, [], TimeSpan.Zero);

    await Assert.That(folded).IsNull()
      .Because("#2815: an engine that cannot fold a window by stream says so, and the origin answers every stream, paged");
  }

  [Test]
  public async Task IntegrityRedecideTypeLanesAsync_WithoutProviderSupport_DecidesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var lane = new IntegrityRepairLedger.DivergenceKey(Guid.Empty, null, "Contracts.TypeA", Guid.Empty);

    var decided = await coordinator.IntegrityRedecideTypeLanesAsync(Guid.Empty,
      [new IntegrityReportObservation(lane, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1)], null, 10, DateTimeOffset.UnixEpoch);

    await Assert.That(decided).IsEqualTo(0).Because("#3223: an engine with no ledger has no row to decide again");
  }

  [Test]
  public async Task IntegrityProveRecheckWindowAsync_WithoutProviderSupport_ProvesNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();

    var outcome = await coordinator.IntegrityProveRecheckWindowAsync(
      new IntegrityRecheckWindowProof { OriginServiceId = Guid.Empty, Since = 0, Through = 1 });

    await Assert.That(outcome).IsNull()
      .Because("#2815: an engine with no ledger proves no slice, so the re-check heals as it did before");
  }

  [Test]
  public async Task IntegrityClaimTypeLaneRecheckAsync_WithoutProviderSupport_ClaimsNothingAsync() {
    IWorkCoordinator coordinator = new MinimalWorkCoordinator();
    var at = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    var claimed = await coordinator.IntegrityClaimTypeLaneRecheckAsync([Guid.Empty], at, new IntegrityGivenUpRearm(8, TimeSpan.FromHours(1), TimeSpan.FromDays(1)), at, 10);

    await Assert.That(claimed).IsEmpty()
      .Because("#2723: an engine with no ledger has no type lane repair gave up on to recheck");
  }
}
