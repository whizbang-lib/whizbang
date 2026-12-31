// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3421, on the inbox: a row whose attempt failed is still leased here until its failure is stored, and the fetch
/// returns every leased row, so a drain of its stream in between used to run its handler again at once, on the attempt
/// that had just failed. A fetch that read the store before the write landed returned the row too, after it was let go. The
/// drain, the dispatch and the failure flush here are the real ones over the real held set; the
/// store is a fake that returns the leased row on every fetch and stores a failure only when the test lets it.
/// </summary>
/// <remarks>Every wait is on a signal: a stream drained, a flush begun, the flusher idle. Nothing waits on time.</remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxFailureHold.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/FailureFlushWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public sealed class InboxFailurePendingHoldTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);

  private sealed class Scenario : IAsyncDisposable {
    private readonly Channel<Guid> _drained = Channel.CreateUnbounded<Guid>();
    private readonly DrainChannel _streams;
    private readonly InboxDrainWorker _drain;
    private readonly InboxDispatchUnitHarness _dispatch;
    private readonly Guid _stream = (Guid)TrackedGuid.New();

    public Scenario(int maxFlushAttempts = 5, int rows = 1, int maxPerStream = 100) {
      Rows = new InboxChannelWriter();
      Store = new LeasedRowStore(_stream, rows);
      var services = new ServiceCollection();
      services.AddSingleton<IWorkCoordinator>(Store).AddSingleton<IReceptorInvoker>(Invoker);
      services.TryAddWhizbangDefaults();
      var provider = services.BuildServiceProvider();
      Failures = new FailureFlushWorker(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new FailureFlushWorkerOptions {
        Flusher = new BatchFlusherOptions { CoalesceWindowMs = 0, MaxFlushAttempts = maxFlushAttempts, FlushRetryBackoffMs = 1 },
      }), NullLogger<FailureFlushWorker>.Instance, NoOpPinnedConnectionPool.Instance) { InboxRows = Rows };
      _dispatch = new InboxDispatchUnitHarness(inbox: Rows, services: services, failures: Failures);
      _streams = new DrainChannel(_drained.Writer);
      _drain = new InboxDrainWorker(provider.GetRequiredService<IServiceScopeFactory>(), new Instance(), _streams, Rows,
        Options.Create(new InboxDrainWorkerOptions { Enabled = true, MaxPerStream = maxPerStream }),
        Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(), NullLogger<InboxDrainWorker>.Instance);
    }

    public InboxChannelWriter Rows { get; }
    public LeasedRowStore Store { get; }
    public FailingHandler Invoker { get; } = new();
    public FailureFlushWorker Failures { get; }

    public async Task StartAsync() {
      await Failures.StartAsync(CancellationToken.None);
      await _drain.StartAsync(CancellationToken.None);
    }

    /// <summary>What a claim's poll does with a stream that has a leased row, then the dispatch of whatever was queued.</summary>
    public async Task OfferTheStreamAsync() {
      await _streams.WriteAsync(_stream);
      _ = await _drained.Reader.ReadAsync().AsTask().WaitAsync(_deadline);
      while (Rows.Reader.TryRead(out var work)) {
        await _dispatch.Worker.DispatchQueuedAsync(work, CancellationToken.None);
      }
    }

    public async ValueTask DisposeAsync() {
      Store.Store.TrySetResult();
      await _drain.StopAsync(CancellationToken.None);
      await Failures.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task AStreamOfferedAgain_BeforeTheFailureIsStored_DoesNotRunTheHandlerAgain_AndItsRetryDoesAsync() {
    await using var scenario = new Scenario();
    await scenario.StartAsync();
    await scenario.OfferTheStreamAsync();
    await scenario.Store.Storing.Task.WaitAsync(_deadline);

    await scenario.OfferTheStreamAsync();
    var runsOnTheFirstAttempt = scenario.Invoker.Runs;
    scenario.Store.Store.SetResult();
    await scenario.Failures.WaitForIdleAsync().WaitAsync(_deadline);
    var heldOnceStored = scenario.Rows.InFlightStreams.Any();
    scenario.Store.Attempts = 2;
    await scenario.OfferTheStreamAsync();

    await Assert.That(runsOnTheFirstAttempt).IsEqualTo(1).Because("the retry belongs to the next claim, after the backoff the stored failure sets");
    await Assert.That(heldOnceStored).IsFalse();
    await Assert.That(scenario.Invoker.Runs).IsEqualTo(2).Because("the next attempt is not held back");
  }

  [Test]
  public async Task AFetchThatReadTheRowBeforeItsFailureLanded_DoesNotRunTheHandlerAgain_AndItsRetryDoesAsync() {
    await using var scenario = new Scenario();
    await scenario.StartAsync();
    await scenario.OfferTheStreamAsync();
    await scenario.Store.Storing.Task.WaitAsync(_deadline);

    // The fetch has read the row as leased; the failure lands and the row is let go before the fetch answers.
    scenario.Store.WhileFetching = async () => {
      scenario.Store.Store.TrySetResult();
      await scenario.Failures.WaitForIdleAsync().WaitAsync(_deadline);
    };
    await scenario.OfferTheStreamAsync();
    var runsOnTheFirstAttempt = scenario.Invoker.Runs;
    scenario.Store.Attempts = 2;
    await scenario.OfferTheStreamAsync();

    await Assert.That(runsOnTheFirstAttempt).IsEqualTo(1).Because("the copy was read before the failure was stored, so it is of the attempt that failed");
    await Assert.That(scenario.Invoker.Runs).IsEqualTo(2).Because("a row passed over is offered again by a later claim");
  }

  [Test]
  public async Task AFetchThatReadTheRowBeforeItsCommitLanded_DoesNotDispatchItAgainAsync() {
    await using var scenario = new Scenario();
    scenario.Invoker.Fails = false;
    await scenario.StartAsync();
    await scenario.OfferTheStreamAsync();

    // What the commit's flush does once the commit landed.
    scenario.Store.WhileFetching = () => {
      scenario.Rows.RemoveInFlight(scenario.Store.Ids[0]);
      return Task.CompletedTask;
    };
    await scenario.OfferTheStreamAsync();

    await Assert.That(scenario.Invoker.Runs).IsEqualTo(1).Because("the row is gone from the store; the fetch read it before");
  }

  [Test]
  public async Task ASecondPage_PassesOverARowLetGoWhileItWasFetchedAsync() {
    // A page of one row is full, so the drain fetches the stream again, through its other path.
    await using var scenario = new Scenario(maxPerStream: 1);
    scenario.Invoker.Fails = false;
    var fetches = 0;
    scenario.Store.WhileFetching = () => {
      if (++fetches == 2) {
        scenario.Rows.RemoveInFlight(scenario.Store.Ids[0]);
      }
      return Task.CompletedTask;
    };
    await scenario.StartAsync();

    await scenario.OfferTheStreamAsync();

    await Assert.That(fetches).IsEqualTo(2);
    await Assert.That(scenario.Rows.InFlightStreams).IsEmpty().Because("the second page's copy was not queued");
  }

  [Test]
  [Arguments(100)]
  [Arguments(1)]
  public async Task TheRowsBehindAFailedOne_WaitForItsRetryAsync(int maxPerStream) {
    await using var scenario = new Scenario(rows: 2, maxPerStream: maxPerStream);
    var (first, second) = (scenario.Store.Ids[0], scenario.Store.Ids[1]);
    await _heldAsync(scenario.Rows, first);
    _ = scenario.Rows.HoldUntilFailureLands(first);
    scenario.Invoker.Fails = false;
    await scenario.StartAsync();

    await scenario.OfferTheStreamAsync();
    var whileTheFailureIsPending = scenario.Invoker.Runs;
    scenario.Rows.ReleaseLandedFailure(first);
    await scenario.OfferTheStreamAsync();

    await Assert.That(whileTheFailureIsPending).IsEqualTo(0).Because("a stream's rows are handled in order, and its first is to be tried again");
    await Assert.That(scenario.Invoker.Handled).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task ASecondPage_StopsAtARowThatFailedWhileItWasFetchedAsync() {
    await using var scenario = new Scenario(rows: 2, maxPerStream: 1);
    var first = scenario.Store.Ids[0];
    var fetches = 0;
    scenario.Store.WhileFetching = () => {
      if (++fetches == 2) {
        _ = scenario.Rows.HoldUntilFailureLands(first);
        scenario.Rows.ReleaseLandedFailure(first);
      }
      return Task.CompletedTask;
    };
    await scenario.StartAsync();

    await scenario.OfferTheStreamAsync();

    await Assert.That(fetches).IsEqualTo(2).Because("the failed row ends the drain of its stream, not only its page");
  }

  [Test]
  public async Task AFetchThatThrows_LeavesNoMarkBehind_AndTheStreamIsDrainedOnItsNextOfferAsync() {
    await using var scenario = new Scenario();
    scenario.Invoker.Fails = false;
    var fetches = 0;
    scenario.Store.WhileFetching = () => ++fetches <= 1 ? throw new TimeoutException("the store did not answer") : Task.CompletedTask;
    await scenario.StartAsync();

    await scenario.OfferTheStreamAsync();
    var afterTheThrow = scenario.Rows.OpenFetches;
    await scenario.OfferTheStreamAsync();

    await Assert.That(afterTheThrow).IsEqualTo((0, 0));
    await Assert.That(scenario.Invoker.Runs).IsEqualTo(1);
  }

  [Test]
  public async Task AFlushThatFailsOnce_KeepsTheRowHeld_UntilTheOneThatLandsAsync() {
    await using var scenario = new Scenario();
    scenario.Store.FailuresBeforeStoring = 1;
    await scenario.StartAsync();
    await scenario.OfferTheStreamAsync();
    await scenario.Store.Storing.Task.WaitAsync(_deadline);

    await scenario.OfferTheStreamAsync();
    var runs = scenario.Invoker.Runs;
    scenario.Store.Store.SetResult();
    await scenario.Failures.WaitForIdleAsync().WaitAsync(_deadline);

    await Assert.That(runs).IsEqualTo(1);
    await Assert.That(scenario.Rows.InFlightStreams).IsEmpty();
  }

  [Test]
  public async Task AFailureThatIsNeverStored_LetsTheRowGoAsync() {
    await using var scenario = new Scenario(maxFlushAttempts: 1);
    scenario.Store.FailuresBeforeStoring = 1;
    await scenario.StartAsync();

    await scenario.OfferTheStreamAsync();
    await scenario.Failures.WaitForIdleAsync().WaitAsync(_deadline);

    await Assert.That(scenario.Rows.InFlightStreams).IsEmpty().Because("the flusher gave the failure up, so nothing else would let the row go");
  }

  [Test]
  public async Task AStop_LetsGoOfTheRowsOfFailuresItLeavesBehindAsync() {
    // A failure flush that never started flushes nothing, not even on the way out.
    var scenario = new Scenario();
    var id = await _heldAsync(scenario.Rows);
    await InboxFailureHold.EnqueueAsync(scenario.Rows, id, () => scenario.Failures.EnqueueAsync(WorkCategory.Inbox, _failure(id)));
    var held = scenario.Rows.IsInFlight(id);

    await scenario.Failures.StopAsync(CancellationToken.None);

    await Assert.That(held).IsTrue();
    await Assert.That(scenario.Rows.IsInFlight(id)).IsFalse();
  }

  [Test]
  public async Task AFlushThatIsSwitchedOff_LetsTheRowGoAsync() {
    var rows = new InboxChannelWriter();
    var id = await _heldAsync(rows);
    var worker = new FailureFlushWorker(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new FailureFlushWorkerOptions { Enabled = false }), NullLogger<FailureFlushWorker>.Instance, NoOpPinnedConnectionPool.Instance) {
      InboxRows = rows,
    };
    await worker.StartAsync(CancellationToken.None);
    await InboxFailureHold.EnqueueAsync(rows, id, () => worker.EnqueueAsync(WorkCategory.Inbox, _failure(id)));

    await worker.StopAsync(CancellationToken.None);

    await Assert.That(rows.IsInFlight(id)).IsFalse();
  }

  [Test]
  public async Task AFailureTheChannelRefuses_LetsTheRowGo_AndIsThrownAsync() {
    var rows = new InboxChannelWriter();
    var id = await _heldAsync(rows);

    await Assert.That(async () => await InboxFailureHold.EnqueueAsync(rows, id, static () => throw new InvalidOperationException("closed")))
      .Throws<InvalidOperationException>();

    await Assert.That(rows.IsInFlight(id)).IsFalse();
  }

  [Test]
  public async Task TheWorkerPipeline_GivesTheFailureFlushTheRowsTheDispatchHoldsAsync() {
    var services = new ServiceCollection().AddLogging();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<FailureFlushWorker>().InboxRows).IsSameReferenceAs(provider.GetRequiredService<IInboxChannelWriter>());
  }

  private static async Task<Guid> _heldAsync(InboxChannelWriter rows, Guid? id = null) {
    var work = InboxDispatchUnitHarness.Work();
    work = work with { MessageId = id ?? work.MessageId };
    await rows.WriteAsync(work);
    _ = rows.Reader.TryRead(out _);
    _ = rows.TryBeginDispatch(work.MessageId);
    return work.MessageId;
  }

  private static MessageFailure _failure(Guid id) => new() { MessageId = id, CompletedStatus = MessageProcessingStatus.None, Error = "it failed" };

  /// <summary>A handler that fails, unless told otherwise.</summary>
  private sealed class FailingHandler : IReceptorInvoker {
    public int Runs => Handled.Count;
    public List<Guid> Handled { get; } = [];
    public bool Fails { get; set; } = true;

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage != LifecycleStage.PostInboxInline) {
        return ValueTask.CompletedTask;
      }
      Handled.Add(envelope.MessageId.Value);
      return Fails ? throw new InvalidOperationException("the handler failed") : ValueTask.CompletedTask;
    }
  }

  /// <summary>The leased rows of one stream, returned by every fetch. A failure is stored once the test lets it be.</summary>
  private sealed class LeasedRowStore(Guid stream, int rows) : NoOpWorkCoordinator, IWorkCoordinator {
    private readonly InboxBatchRow[] _rows = [.. Enumerable.Range(0, rows).Select(_ => _leased(stream))];
    private int _failed;

    public IReadOnlyList<Guid> Ids => [.. _rows.Select(static r => r.MessageId)];

    /// <summary>Runs after a fetch has read the rows and before it returns them.</summary>
    public Func<Task> WhileFetching { get; set; } = static () => Task.CompletedTask;

    public int Attempts { get; set; } = 1;
    public int FailuresBeforeStoring { get; set; }
    public TaskCompletionSource Storing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Store { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream = 100, CancellationToken cancellationToken = default) {
      InboxBatchRow[] read = [.. _rows.Select(r => r with { Attempts = Attempts })];
      await WhileFetching();
      return read;
    }

    public async Task ReportFailuresAsync(WorkCategory category, IReadOnlyList<MessageFailure> failures, CancellationToken cancellationToken = default) {
      if (_failed++ < FailuresBeforeStoring) {
        throw new TimeoutException("the store did not answer");
      }
      Storing.TrySetResult();
      await Store.Task.WaitAsync(cancellationToken);
    }

    private static InboxBatchRow _leased(Guid stream) {
      var id = (Guid)TrackedGuid.New();
      var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
      var envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox, CompletesAfterHandling = true },
      };
      return new InboxBatchRow {
        MessageId = id,
        StreamId = stream,
        HandlerName = "handler",
        MessageType = "System.Text.Json.JsonElement, System.Text.Json",
        EventData = JsonSerializer.Serialize(envelope, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))),
        Metadata = "{}",
        Status = 1,
        Attempts = 1,
      };
    }
  }

  /// <summary>The drain's streams, and a signal each time one is drained.</summary>
  private sealed class DrainChannel(ChannelWriter<Guid> drained) : IInboxDrainChannel {
    private readonly Channel<Guid> _streams = Channel.CreateUnbounded<Guid>();
    public ChannelReader<Guid> Reader => _streams.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) => _streams.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _streams.Writer.TryWrite(streamId);
    public void MarkDrained(Guid streamId) => drained.TryWrite(streamId);
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "svc";
    public string HostName => "host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }
}
