// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The outbox drain takes a schedule occurrence up before its first delivery (#3410). A fire stores its occurrence
/// leased to the instance that fired it, and a cancel of the schedule removes it until that instance's drain has taken
/// it up. So the drain asks the store, once, before anything of a just-fired occurrence runs: told the row is no longer
/// its own (the cancel won), it delivers nothing, completes nothing and reports no failure, and it holds the row's
/// stream for the cycle. An occurrence a claim leased and a row that is no occurrence ask nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IWorkCoordinator.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private static ServiceProvider _servicesWith(IReceptorInvoker invoker, IWorkCoordinator coordinator) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(invoker);
    services.AddSingleton(coordinator);
    return services.BuildServiceProvider();
  }

  private static OutboxDrainWorker _takeUpWorker(
      ServiceProvider sp, IServiceInstanceProvider instance, CompletionChannel completion, FailureChannel failure,
      IMessagePublishStrategy publish, ILogger<OutboxDrainWorker>? logger = null, IOccurrencePublishGate? gate = null) =>
    new(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: instance,
      drainChannel: new DrainChannel(),
      completionChannel: completion,
      failureChannel: failure,
      options: Microsoft.Extensions.Options.Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      jsonOptions: _jsonOpts,
      logger: logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new PassthroughDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions())) {
      OccurrenceGate = gate,
    };

  /// <summary>
  /// The race the cancel won, seen from the drain: the row it fetched was removed before it took it up. The receptor
  /// runs zero times, the pre-fire hook is not asked, and nothing is completed, failed or dead-lettered for the row.
  /// </summary>
  [Test]
  public async Task AnOccurrenceCanceledUnderTheDrain_IsNotDelivered_AndNothingIsReportedForIt_OnTheSingleRowPathAsync() {
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Answer = false };
    var gate = new ScriptedGate(OccurrencePublishDecision.Proceed);
    var instance = new ServiceInstanceProvider();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, instance, completion, failure, new ThrowIfCalledPublishStrategy(), gate: gate);
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_occurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(coordinator.Asked).IsEquivalentTo([(messageId, instance.InstanceId)]);
    await Assert.That(published).IsFalse();
    await Assert.That(invoker.Stages).IsEmpty().Because("a canceled occurrence reaches no receptor");
    await Assert.That(gate.Asked).IsEmpty().Because("the pre-fire hook has nothing to decide about a row that is not this drain's");
    await Assert.That(completion.AllIds).IsEmpty().Because("there is no row to complete, and no outcome to record on its run");
    await Assert.That(failure.All).IsEmpty().Because("a canceled occurrence did not fail: it is not retried or dead-lettered");
  }

  [Test]
  public async Task AnOccurrenceCanceledUnderTheDrain_IsLeftOutOfTheBatch_AndHoldsItsStreamForTheCycle_OnTheBulkPathAsync() {
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Answer = false };
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, new ServiceInstanceProvider(), completion, failure, bulk);
    var streamId = (Guid)TrackedGuid.New();
    var occurrenceId = (Guid)TrackedGuid.New();
    var behindId = (Guid)TrackedGuid.New();
    var laterBatchId = (Guid)TrackedGuid.New();
    var otherStreamId = (Guid)TrackedGuid.New();

    await worker.PublishBulkAsync(
      [_occurrenceRow(occurrenceId, streamId), _row(behindId, streamId), _row(otherStreamId, (Guid)TrackedGuid.New())], CancellationToken.None);
    await worker.PublishBulkAsync([_row(laterBatchId, streamId)], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(coordinator.Asked.Select(a => a.Occurrence)).IsEquivalentTo([occurrenceId]);
    await Assert.That(bulk.BatchCalls.SelectMany(b => b).Select(w => w.MessageId)).IsEquivalentTo([otherStreamId])
      .Because("the row may still be there, held by another instance: nothing behind it on its stream goes out this cycle");
    await Assert.That(completion.AllIds).IsEquivalentTo([otherStreamId]);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>The race the drain won: the store is asked once, before anything of the occurrence runs, and it is delivered.</summary>
  [Test]
  public async Task AnOccurrenceTheDrainTookUp_IsDelivered_AfterTheStoreWasAskedOnceAsync() {
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Answer = true };
    var instance = new ServiceInstanceProvider();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, instance, completion, failure, new PublishStrategy());
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_occurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsTrue();
    await Assert.That(coordinator.Asked).IsEquivalentTo([(messageId, instance.InstanceId)]);
    await Assert.That(coordinator.StagesRunWhenAsked).IsEqualTo(0).Because("the take-up comes before anything of the occurrence runs");
    await Assert.That(invoker.Stages).Contains(LifecycleStage.PreOutboxInline);
    await Assert.That(completion.AllIds).IsEquivalentTo([messageId]);
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task AnOccurrenceAClaimLeased_AndARowThatIsNoOccurrence_AskNothingAsync() {
    var completion = new CompletionChannel();
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Answer = false };
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, new ServiceInstanceProvider(), completion, new FailureChannel(), bulk);
    var retried = (Guid)TrackedGuid.New();
    var ordinary = (Guid)TrackedGuid.New();

    await worker.PublishBulkAsync([
      _occurrenceRow(retried, (Guid)TrackedGuid.New()) with { Attempts = 1 }, _row(ordinary, (Guid)TrackedGuid.New()),
    ], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(coordinator.Asked).IsEmpty()
      .Because("a claim counted the retry's attempt, so a cancel leaves it to finish; an ordinary row costs no statement");
    await Assert.That(completion.AllIds).IsEquivalentTo([retried, ordinary]);
  }

  [Test]
  public async Task WhenTheStoreCannotBeAsked_TheOccurrenceIsNotDelivered_AndTheFaultIsLoggedAsync() {
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Throws = new TimeoutException("the store did not answer") };
    var logger = new TakeUpLogger();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, new ServiceInstanceProvider(), completion, failure, new ThrowIfCalledPublishStrategy(), logger);
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_occurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);

    await Assert.That(published).IsFalse();
    await Assert.That(invoker.Stages).IsEmpty().Because("delivering unasked could run an occurrence a cancel recorded as canceled");
    await Assert.That(completion.AllIds).IsEmpty();
    await Assert.That(failure.All).IsEmpty().Because("the row keeps its lease and is offered again; the occurrence itself did not fail");
    var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
    await Assert.That(warning.Message).Contains(messageId.ToString());
    await Assert.That(warning.Exception).IsTypeOf<TimeoutException>();
  }

  [Test]
  public async Task AStopWhileTheStoreIsAsked_IsNotTakenForAFaultAsync() {
    var invoker = new CapturingReceptorInvoker();
    var coordinator = new TakeUpCoordinator(invoker) { Throws = new OperationCanceledException() };
    var logger = new TakeUpLogger();
    await using var sp = _servicesWith(invoker, coordinator);
    var worker = _takeUpWorker(sp, new ServiceInstanceProvider(), new CompletionChannel(), new FailureChannel(), new ThrowIfCalledPublishStrategy(), logger);

    await Assert.That(async () => await worker.PublishOneAsync(_occurrenceRow((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()), CancellationToken.None))
      .Throws<OperationCanceledException>();
    await Assert.That(logger.Entries).IsEmpty();
    await Assert.That(invoker.Stages).IsEmpty();
  }

  [Test]
  public async Task ACoordinatorWithNoStore_AnswersThatTheOccurrenceIsTheCallersAsync() {
    IWorkCoordinator coordinator = new GapWorkCoordinatorForTakeUp();

    await Assert.That(await coordinator.TakeUpOccurrenceAsync((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New())).IsTrue()
      .Because("a coordinator with no store has no cancel to meet");
  }

  private sealed class TakeUpCoordinator(CapturingReceptorInvoker invoker) : IWorkCoordinator {
    public bool Answer { get; init; }
    public Exception? Throws { get; init; }
    public System.Collections.Concurrent.ConcurrentQueue<(Guid Occurrence, Guid Instance)> Asked { get; } = new();
    public int StagesRunWhenAsked { get; private set; } = -1;

    public Task<bool> TakeUpOccurrenceAsync(Guid occurrenceId, Guid instanceId, CancellationToken cancellationToken = default) {
      Asked.Enqueue((occurrenceId, instanceId));
      StagesRunWhenAsked = invoker.Stages.Count;
      return Throws is null ? Task.FromResult(Answer) : Task.FromException<bool>(Throws);
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], PerspectiveWork = [] });
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  // A coordinator that overrides nothing of the take-up: the interface's own answer.
  private sealed class GapWorkCoordinatorForTakeUp : IWorkCoordinator {
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], PerspectiveWork = [] });
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class TakeUpLogger : ILogger<OutboxDrainWorker> {
    public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Enqueue((logLevel, formatter(state, exception), exception));
  }
}
