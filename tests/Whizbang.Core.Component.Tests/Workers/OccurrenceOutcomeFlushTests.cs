// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3406: the completion and failure flushes say what became of each schedule occurrence in their batch, from the
/// ledger the pre-fire gate writes, so the store records it in the statement that completes or fails the outbox row. A
/// message that is not an occurrence is named nowhere, and a batch with no occurrence in flight is flushed as before.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxCompletionFlushWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/FailureFlushWorker.cs</code-under-test>
[Category("Component")]
public class OccurrenceOutcomeFlushTests {
  private static readonly Guid _instance = Guid.Parse("0196f1aa-0000-7000-8000-00000000aaaa");

  private abstract class Coordinator : IWorkCoordinator {
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default)
      => throw new InvalidOperationException("not used");
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  // Records the completion that carries outcomes, and the failures reported by category.
  private sealed class RecordingCoordinator : Coordinator, IWorkCoordinator {
    public TaskCompletionSource<(Guid[] Ids, OccurrenceOutcome[]? Outcomes)> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> Reported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Dictionary<WorkCategory, MessageFailure[]> Failures { get; } = [];
    private readonly Lock _gate = new();
    public int ExpectedCategories { get; init; } = 1;

    public Task<int> CompleteOutboxPublishedAsync(
        IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs, IReadOnlyList<Guid>? sentWithoutPosition,
        IReadOnlyList<OccurrenceOutcome>? occurrenceOutcomes, bool debugMode, CancellationToken cancellationToken = default) {
      Completed.TrySetResult(([.. ids], occurrenceOutcomes is null ? null : [.. occurrenceOutcomes]));
      return Task.FromResult(ids.Count);
    }

    public Task ReportFailuresAsync(WorkCategory category, IReadOnlyList<MessageFailure> failures, CancellationToken cancellationToken = default) {
      lock (_gate) {
        Failures[category] = [.. failures];
        if (Failures.Count >= ExpectedCategories) {
          Reported.TrySetResult(true);
        }
      }
      return Task.CompletedTask;
    }
  }

  // A coordinator written before outcomes existed: it implements the completion that names none.
  private sealed class EarlierCoordinator : Coordinator, IWorkCoordinator {
    public TaskCompletionSource<Guid[]> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs,
        IReadOnlyList<Guid>? sentWithoutPosition, bool debugMode, CancellationToken cancellationToken = default) {
      Completed.TrySetResult([.. ids]);
      return Task.FromResult(ids.Count);
    }
  }

  private static ServiceProvider _services(IWorkCoordinator coordinator, OccurrenceRunLedger? ledger, bool withInstance = true) {
    var services = new ServiceCollection();
    services.AddSingleton(coordinator);
    if (ledger is not null) {
      services.AddSingleton(ledger);
    }
    if (withInstance) {
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_instance, "flush-svc", "flush-host", processId: 1));
    }
    return services.BuildServiceProvider();
  }

  private static OutboxCompletionFlushWorker _completions(ServiceProvider services) => new(
    services.GetRequiredService<IServiceScopeFactory>(),
    Options.Create(new OutboxCompletionFlushWorkerOptions {
      Flusher = new BatchFlusherOptions { MaxBatchSize = 100, CoalesceWindowMs = 25, ImmediateFlushThreshold = 2, ChannelCapacity = 1_000 },
    }),
    Options.Create(new WorkCoordinatorOptions()),
    NullLogger<OutboxCompletionFlushWorker>.Instance,
    NoOpPinnedConnectionPool.Instance);

  private static FailureFlushWorker _failures(ServiceProvider services, int threshold) => new(
    services.GetRequiredService<IServiceScopeFactory>(),
    Options.Create(new FailureFlushWorkerOptions {
      Flusher = new BatchFlusherOptions { MaxBatchSize = 100, CoalesceWindowMs = 25, ImmediateFlushThreshold = threshold, ChannelCapacity = 1_000 },
    }),
    NullLogger<FailureFlushWorker>.Instance,
    NoOpPinnedConnectionPool.Instance);

  private static MessageFailure _failure(Guid id) => new() { MessageId = id, CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" };

  [Test]
  [Timeout(60_000)]
  public async Task ACompletedOccurrence_IsFlushedWithItsOutcome_AndAPlainMessageWithNoneAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var coordinator = new RecordingCoordinator();
    await using var services = _services(coordinator, ledger);
    var worker = _completions(services);
    var occurrence = TrackedGuid.New().Value;
    var plain = TrackedGuid.New().Value;
    ledger.Begin(occurrence);
    clock.Advance(TimeSpan.FromMilliseconds(120));

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(occurrence, cancellationToken);
    await worker.EnqueueAsync(plain, cancellationToken);
    var (ids, outcomes) = await coordinator.Completed.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    Guid[] bothIds = [occurrence, plain];
    OccurrenceOutcome[] theOccurrenceAlone = [new(occurrence, ScheduleRunStatus.Succeeded, 120, _instance, null)];
    await Assert.That(ids).IsEquivalentTo(bothIds);
    await Assert.That(outcomes).IsEquivalentTo(theOccurrenceAlone)
      .Because("only the occurrence is named; the plain message costs the store nothing");
    await Assert.That(ledger.IsEmpty).IsTrue().Because("the outcome landed, so the attempt is forgotten");
  }

  [Test]
  [Timeout(60_000)]
  public async Task ADroppedOccurrence_IsFlushedWithWhatTheHookDecided_AndNoInstanceWhenTheHostNamesNoneAsync(CancellationToken cancellationToken) {
    var ledger = new OccurrenceRunLedger();
    var coordinator = new RecordingCoordinator();
    await using var services = _services(coordinator, ledger, withInstance: false);
    var worker = _completions(services);
    var skipped = TrackedGuid.New().Value;
    var stillInFlight = TrackedGuid.New().Value;
    ledger.Decide(skipped, ScheduleRunStatus.Skipped, "skipped by pre-fire hook");
    ledger.Begin(stillInFlight);

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(skipped, cancellationToken);
    await worker.EnqueueAsync(TrackedGuid.New().Value, cancellationToken);
    var (_, outcomes) = await coordinator.Completed.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    OccurrenceOutcome[] whatTheHookDecided = [new(skipped, ScheduleRunStatus.Skipped, null, null, "skipped by pre-fire hook")];
    await Assert.That(outcomes).IsEquivalentTo(whatTheHookDecided);
    await Assert.That(ledger.TryRead(stillInFlight, out _)).IsTrue().Because("an occurrence not in the batch keeps its attempt");
    await Assert.That(ledger.TryRead(skipped, out _)).IsFalse();
  }

  [Test]
  [Timeout(60_000)]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ABatchWithNoOccurrence_NamesNoOutcomeAsync(bool occurrenceInFlightElsewhere, CancellationToken cancellationToken) {
    var ledger = new OccurrenceRunLedger();
    if (occurrenceInFlightElsewhere) {
      ledger.Begin(TrackedGuid.New().Value);
    }
    var coordinator = new RecordingCoordinator();
    await using var services = _services(coordinator, ledger);
    var worker = _completions(services);

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(TrackedGuid.New().Value, cancellationToken);
    await worker.EnqueueAsync(TrackedGuid.New().Value, cancellationToken);
    var (ids, outcomes) = await coordinator.Completed.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(ids.Length).IsEqualTo(2);
    await Assert.That(outcomes).IsNull();
    await Assert.That(ledger.IsEmpty).IsEqualTo(!occurrenceInFlightElsewhere);
  }

  [Test]
  public async Task ReadingTheOutcomes_LeavesThemForAFlushThatIsRetriedAsync() {
    var ledger = new OccurrenceRunLedger();
    var occurrence = TrackedGuid.New().Value;
    ledger.Begin(occurrence);

    var first = OutboxCompletionFlushWorker.OccurrenceOutcomes(ledger, [occurrence], _instance);
    var second = OutboxCompletionFlushWorker.OccurrenceOutcomes(ledger, [occurrence], _instance);

    await Assert.That(first!.Count).IsEqualTo(1);
    await Assert.That(second!.Single().OccurrenceId).IsEqualTo(occurrence).Because("a completion that failed is flushed again with the same outcome");
  }

  [Test]
  [Timeout(60_000)]
  public async Task ACoordinatorThatKeepsNoRunHistory_CompletesTheRowsAloneAsync(CancellationToken cancellationToken) {
    var ledger = new OccurrenceRunLedger();
    var coordinator = new EarlierCoordinator();
    await using var services = _services(coordinator, ledger);
    var worker = _completions(services);
    var occurrence = TrackedGuid.New().Value;
    ledger.Begin(occurrence);

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(occurrence, cancellationToken);
    await worker.EnqueueAsync(TrackedGuid.New().Value, cancellationToken);
    var ids = await coordinator.Completed.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(ids).Contains(occurrence).Because("the interface's default hands the rows to the completion the store implements");
  }

  [Test]
  [Timeout(60_000)]
  public async Task AFailedOccurrence_IsReportedWithHowLongItsAttemptTookAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var coordinator = new RecordingCoordinator { ExpectedCategories = 2 };
    await using var services = _services(coordinator, ledger);
    var worker = _failures(services, threshold: 3);
    var occurrence = TrackedGuid.New().Value;
    var plain = TrackedGuid.New().Value;
    var inbox = TrackedGuid.New().Value;
    ledger.Begin(occurrence);
    ledger.Begin(inbox);   // an id the ledger knows, failing in another category: only outbox failures are occurrences
    clock.Advance(TimeSpan.FromMilliseconds(75));

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(WorkCategory.Outbox, _failure(occurrence), cancellationToken);
    await worker.EnqueueAsync(WorkCategory.Outbox, _failure(plain), cancellationToken);
    await worker.EnqueueAsync(WorkCategory.Inbox, _failure(inbox), cancellationToken);
    _ = await coordinator.Reported.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    var outbox = coordinator.Failures[WorkCategory.Outbox];
    await Assert.That(outbox.Single(f => f.MessageId == occurrence).DurationMilliseconds).IsEqualTo(75);
    await Assert.That(outbox.Single(f => f.MessageId == plain).DurationMilliseconds).IsNull();
    await Assert.That(coordinator.Failures[WorkCategory.Inbox].Single().DurationMilliseconds).IsNull();
    await Assert.That(ledger.TryRead(occurrence, out _)).IsFalse().Because("the failure landed, so the attempt is forgotten; its retry begins a new one");
    await Assert.That(ledger.TryRead(inbox, out _)).IsTrue();
  }

  [Test]
  [Timeout(60_000)]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AFailure_WithNoOccurrenceInFlight_IsReportedAsItIsAsync(bool ledgerRegistered, CancellationToken cancellationToken) {
    var coordinator = new RecordingCoordinator();
    await using var services = _services(coordinator, ledgerRegistered ? new OccurrenceRunLedger() : null);
    var worker = _failures(services, threshold: 1);
    var failure = _failure(TrackedGuid.New().Value);

    await worker.StartAsync(cancellationToken);
    await worker.EnqueueAsync(WorkCategory.Outbox, failure, cancellationToken);
    _ = await coordinator.Reported.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coordinator.Failures[WorkCategory.Outbox].Single()).IsEqualTo(failure);
  }
}
