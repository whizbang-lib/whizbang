// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A schedule occurrence whose receptor failed is not delivered again before its failure has landed (#3364, #3421).
/// The failed row stays leased until the failure flush writes it, and until then a later drain of its stream fetches the
/// same row on the same attempt. Now that a stage that threw gives its claim back, so the retry can run the receptor,
/// that fetch would run the receptor again at once: with no backoff, and for an at-most-once occurrence a second time
/// it must never have. The drain remembers the attempt whose delivery failed and delivers nothing of that attempt
/// again; the retry, which a new claim brings on the next attempt, runs the receptor.
/// </summary>
/// <remarks>
/// The interleaving is fixed by construction: the failure channel only records, so the failure never lands, and the
/// stream is offered again by handing the worker the same row. The receptor invoker and the stage tracker are the real
/// ones, so what stops the second run is the drain and not a stage claim.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/FailedDeliveryMemo.cs</code-under-test>
public partial class OutboxDrainWorkerCoverageTests {
  private const int AT_LEAST_ONCE = 0;
  private const int AT_MOST_ONCE = 1;

  [Test]
  [Arguments(AT_LEAST_ONCE)]
  [Arguments(AT_MOST_ONCE)]
  public async Task AFailedOccurrence_FetchedAgainBeforeItsFailureLands_IsNotDeliveredAgain_OnTheSingleRowPathAsync(int deliveryGuarantee) {
    var refetch = new RefetchHarness(failures: 1);
    var worker = _buildDirectCallWorker(refetch.Failures, refetch.Completions, new ThrowIfCalledPublishStrategy(),
      deserializer: new PassthroughDeserializer(), sp: refetch.Services);
    var row = RefetchHarness.Row(deliveryGuarantee, attempts: 1);

    var first = await worker.PublishOneAsync(row, CancellationToken.None);
    // The failure flush is held: nothing has landed. The stream is offered again and the same row is fetched.
    var second = await worker.PublishOneAsync(row, CancellationToken.None);
    var third = await worker.PublishOneAsync(row, CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(first || second || third).IsFalse();
    await Assert.That(refetch.ReceptorRuns).IsEqualTo(1)
      .Because("the receptor that failed is not run again on the attempt that failed, whose failure has not landed");
    await Assert.That(refetch.Gate.Asked.Count).IsEqualTo(1).Because("the pre-fire hook is not asked about it again either");
    await Assert.That(refetch.Failures.All.Count).IsEqualTo(1).Because("one failure is reported for one failed attempt");
    await Assert.That(refetch.Completions.AllIds).IsEmpty();
  }

  [Test]
  public async Task AnAtMostOnceOccurrence_ThatFailedOnTheBulkPath_IsNotDeliveredAgain_WhenItsStreamIsDrainedBeforeItsFailureLandsAsync() {
    var refetch = new RefetchHarness(failures: 1);
    var strategy = new BulkSuccessStrategy();
    var worker = _buildDirectCallWorker(refetch.Failures, refetch.Completions, strategy,
      deserializer: new PassthroughDeserializer(), sp: refetch.Services);
    var row = RefetchHarness.Row(AT_MOST_ONCE, attempts: 1);

    await worker.PublishBulkAsync([row], CancellationToken.None);
    // The failure has not landed, and the stream's own drain fetches the row again.
    var again = await worker.PublishOneAsync(row, CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(again).IsFalse();
    await Assert.That(refetch.ReceptorRuns).IsEqualTo(1)
      .Because("an at-most-once occurrence is never delivered a second time, whatever is fetched before its failure lands");
    await Assert.That(refetch.Failures.All.Count).IsEqualTo(1);
    await Assert.That(strategy.BatchCalls).IsEmpty();
    await Assert.That(refetch.Completions.AllIds).IsEmpty();
  }

  [Test]
  public async Task AFailedOccurrence_ClaimedAgainOnItsNextAttempt_RunsItsReceptorAgain_AndIsCompletedAsync() {
    var refetch = new RefetchHarness(failures: 1);
    var worker = _buildDirectCallWorker(refetch.Failures, refetch.Completions, new SucceedingPublishStrategy(),
      deserializer: new PassthroughDeserializer(), sp: refetch.Services);
    var row = RefetchHarness.Row(AT_LEAST_ONCE, attempts: 1);

    _ = await worker.PublishOneAsync(row, CancellationToken.None);
    _ = await worker.PublishOneAsync(row, CancellationToken.None);
    // The failure landed and the backoff ran out: the row is claimed again, which is what counts an attempt.
    var retried = await worker.PublishOneAsync(row with { Attempts = 2 }, CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(retried).IsTrue();
    await Assert.That(refetch.ReceptorRuns).IsEqualTo(2).Because("the retry runs the receptor that failed");
    await Assert.That(refetch.Completions.AllIds).IsEquivalentTo([row.MessageId]);
    await Assert.That(refetch.Failures.All.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AnOccurrenceThatFailsAgainOnItsRetry_IsHeldAgainOnThatAttemptAsync() {
    var refetch = new RefetchHarness(failures: 2);
    var worker = _buildDirectCallWorker(refetch.Failures, refetch.Completions, new ThrowIfCalledPublishStrategy(),
      deserializer: new PassthroughDeserializer(), sp: refetch.Services);
    var row = RefetchHarness.Row(AT_LEAST_ONCE, attempts: 1);

    _ = await worker.PublishOneAsync(row, CancellationToken.None);
    _ = await worker.PublishOneAsync(row with { Attempts = 2 }, CancellationToken.None);
    _ = await worker.PublishOneAsync(row with { Attempts = 2 }, CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(refetch.ReceptorRuns).IsEqualTo(2).Because("each attempt runs the receptor once");
    await Assert.That(refetch.Failures.All.Count).IsEqualTo(2);
  }

  /// <summary>
  /// A drain host with the real receptor invoker and stage tracker, one receptor at PreOutboxInline that fails its
  /// first runs, and a pre-fire gate that lets every occurrence through and records what it was asked.
  /// </summary>
  private sealed class RefetchHarness {
    private int _receptorRuns;

    public RefetchHarness(int failures) {
      var registry = new AnyMessageRegistry(new ReceptorInfo(typeof(System.Text.Json.JsonElement), "occurrence-receptor", (_, _, _, _, _) =>
        Interlocked.Increment(ref _receptorRuns) <= failures
          ? throw new TimeoutException("the receptor's dependency did not answer")
          : ValueTask.FromResult<object?>(null)));
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton(new LifecycleStageTracker());
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
      services.AddSingleton<IOccurrencePublishGate>(Gate);
      Services = services.BuildServiceProvider();
    }

    public ServiceProvider Services { get; }
    public FailureChannel Failures { get; } = new();
    public CompletionChannel Completions { get; } = new();
    public ScriptedGate Gate { get; } = new(OccurrencePublishDecision.Proceed);
    public int ReceptorRuns => Volatile.Read(ref _receptorRuns);

    public static OutboxBatchRow Row(int deliveryGuarantee, int attempts) =>
      _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), attempts) with {
        Destination = null,
        Metadata = $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "deliveryGuarantee": {{deliveryGuarantee}}, "authorityPrincipalId": null, "authorityClaims": null}""",
      };
  }

  private sealed class AnyMessageRegistry(ReceptorInfo receptor) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      stage == LifecycleStage.PreOutboxInline ? [receptor] : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class SucceedingPublishStrategy : IMessagePublishStrategy {
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      Task.FromResult(new MessagePublishResult { MessageId = work.MessageId, Success = true, CompletedStatus = MessageProcessingStatus.Published });
  }
}
