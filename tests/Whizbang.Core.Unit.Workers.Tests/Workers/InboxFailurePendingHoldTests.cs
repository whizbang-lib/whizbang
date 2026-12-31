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
/// that had just failed. The drain, the dispatch and the failure flush here are the real ones over the real held set; the
/// store is a fake that returns the leased row on every fetch and stores a failure only when the test lets it.
/// </summary>
/// <remarks>Every wait is on a signal: a stream drained, a flush begun, the flusher idle. Nothing waits on time.</remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxFailureHold.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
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

    public Scenario(int maxFlushAttempts = 5) {
      Rows = new InboxChannelWriter();
      Store = new LeasedRowStore(_stream);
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
        Options.Create(new InboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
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

  private static async Task<Guid> _heldAsync(InboxChannelWriter rows) {
    var work = InboxDispatchUnitHarness.Work();
    await rows.WriteAsync(work);
    _ = rows.TryBeginDispatch(work.MessageId);
    return work.MessageId;
  }

  private static MessageFailure _failure(Guid id) => new() { MessageId = id, CompletedStatus = MessageProcessingStatus.None, Error = "it failed" };

  /// <summary>A handler that fails every time.</summary>
  private sealed class FailingHandler : IReceptorInvoker {
    public int Runs { get; private set; }

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage != LifecycleStage.PostInboxInline) {
        return ValueTask.CompletedTask;
      }
      Runs++;
      throw new InvalidOperationException("the handler failed");
    }
  }

  /// <summary>One leased row, returned by every fetch until its failure is stored, which waits for the test.</summary>
  private sealed class LeasedRowStore(Guid stream) : NoOpWorkCoordinator, IWorkCoordinator {
    private readonly InboxBatchRow _row = _leased(stream);
    private int _failed;

    public int Attempts { get; set; } = 1;
    public int FailuresBeforeStoring { get; set; }
    public TaskCompletionSource Storing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Store { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream = 100, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<InboxBatchRow>>([_row with { Attempts = Attempts }]);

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
