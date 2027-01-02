// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// What an operator sees when the dispatcher runs with tracing and metrics switched on: every dispatch
/// overload starts a "Dispatch &lt;type&gt;" span carrying the message type, message id and correlation
/// id; a send is counted as dispatched under the "send" pattern with its duration recorded; a failed
/// send is counted as an error tagged with the exception type. Without a listener and without
/// registered metrics the same calls must still succeed, which the rest of the dispatcher suite proves;
/// these tests cover the instrumented arm.
/// </summary>
/// <remarks>
/// The messages are this class's own, so spans and measurements from other tests (an ActivityListener
/// is process-wide) can never be mistaken for these, and the cases run one at a time so a case only
/// ever sees its own spans. Metrics go to a meter factory of the test's own.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
[NotInParallel(nameof(DispatcherObservabilityTests))]
public class DispatcherObservabilityTests {
  public record ObservedCommand(Guid Id);
  public record ObservedResult(Guid Id);
  public record ObservedFailingCommand(Guid Id);

  public sealed class ObservedReceptor : IReceptor<ObservedCommand, ObservedResult> {
    public ValueTask<ObservedResult> HandleAsync(ObservedCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new ObservedResult(message.Id));
  }

  public sealed class ObservedFailingReceptor : IReceptor<ObservedFailingCommand, ObservedResult> {
    public ValueTask<ObservedResult> HandleAsync(ObservedFailingCommand message, CancellationToken cancellationToken = default) =>
      throw new TimeoutException("the downstream call timed out");
  }

  public record ObservedVoidCommand(Guid Id);
  public record ObservedSyncCommand(Guid Id);
  public record ObservedCascadingCommand(Guid Id);
  public record ObservedFirstEvent([property: StreamId] Guid Id) : IEvent;
  public record ObservedSecondEvent([property: StreamId] Guid Id) : IEvent;

  public sealed class ObservedVoidReceptor : IReceptor<ObservedVoidCommand> {
    public ValueTask HandleAsync(ObservedVoidCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  public sealed class ObservedSyncReceptor : ISyncReceptor<ObservedSyncCommand> {
    public void Handle(ObservedSyncCommand message) {
      // Nothing to do: the test reads the time the dispatcher recorded around this call.
    }
  }

  public sealed class ObservedCascadingReceptor : IReceptor<ObservedCascadingCommand, (ObservedFirstEvent, ObservedSecondEvent)> {
    public ValueTask<(ObservedFirstEvent, ObservedSecondEvent)> HandleAsync(ObservedCascadingCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult((new ObservedFirstEvent(message.Id), new ObservedSecondEvent(message.Id)));
  }

  private sealed class Instrumented : IDisposable {
    private readonly ActivityListener _listener;
    private readonly List<Activity> _stopped = [];
    private readonly TestMeterFactory _meters = new();
    public MetricAssertionHelper Metrics { get; }
    public DispatcherMetrics Instruments { get; }
    public IDispatcher Dispatcher { get; }

    public Instrumented() {
      _listener = new ActivityListener {
        ShouldListenTo = s => s.Name == "Whizbang.Execution",
        Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = a => {
          if (a.OperationName.StartsWith("Dispatch Observed", StringComparison.Ordinal)) {
            lock (_stopped) { _stopped.Add(a); }
          }
        }
      };
      ActivitySource.AddActivityListener(_listener);

      var services = new ServiceCollection();
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
      Instruments = new DispatcherMetrics(new WhizbangMetrics(_meters));
      services.AddSingleton(Instruments);
      services.AddReceptors();
      services.AddWhizbangDispatcher();
      Dispatcher = services.BuildServiceProvider().GetRequiredService<IDispatcher>();
      Metrics = new MetricAssertionHelper([.. _meters.CreatedMeters]);
    }

    /// <summary>The one span this test's dispatch produced for the message id (or, unfiltered, for the type).</summary>
    public Activity SpanFor(string operation, string? messageId = null) {
      lock (_stopped) {
        return _stopped.Single(a => a.OperationName == operation
                                 && (messageId is null || Equals(a.GetTagItem("whizbang.message.id"), messageId)));
      }
    }

    public double Counted(string instrument, string tag, string value) =>
      Metrics.GetByName(instrument).Where(m => m.Tags.GetValueOrDefault(tag) == value).Sum(m => m.Value);

    public void Dispose() {
      _listener.Dispose();
      Metrics.Dispose();
      _meters.Dispose();
    }
  }

  private static async Task _assertSpanAsync(Activity span, string? correlationId = null) {
    await Assert.That((string?)span.GetTagItem("whizbang.message.type")).Contains("Observed");
    await Assert.That(span.GetTagItem("whizbang.message.id")).IsNotNull();
    if (correlationId is not null) {
      await Assert.That(span.GetTagItem("whizbang.correlation.id")).IsEqualTo(correlationId);
    } else {
      await Assert.That(span.GetTagItem("whizbang.correlation.id")).IsNotNull();
    }
  }

  private static async Task _assertSendCountedAsync(Instrumented instrumented) {
    await Assert.That(instrumented.Counted("whizbang.dispatcher.messages_dispatched", "pattern", "send")).IsEqualTo(1)
      .Because("one send is one dispatched message, under the send pattern");
    await Assert.That(instrumented.Metrics.GetByName("whizbang.dispatcher.send.duration")).Count().IsEqualTo(1);
  }

  [Test]
  public async Task SendAsync_WithContext_TracesAndCountsTheSendAsync() {
    using var instrumented = new Instrumented();
    var context = MessageContext.New();

    var receipt = await instrumented.Dispatcher.SendAsync(new ObservedCommand(Guid.CreateVersion7()), context);

    await _assertSpanAsync(instrumented.SpanFor("Dispatch ObservedCommand", receipt.MessageId.ToString()), context.CorrelationId.ToString());
    await _assertSendCountedAsync(instrumented);
  }

  [Test]
  public async Task SendAsync_WithContextAndOptions_TracesAndCountsTheSendAsync() {
    using var instrumented = new Instrumented();
    var context = MessageContext.New();

    var receipt = await instrumented.Dispatcher.SendAsync(new ObservedCommand(Guid.CreateVersion7()), context, new DispatchOptions());

    await _assertSpanAsync(instrumented.SpanFor("Dispatch ObservedCommand", receipt.MessageId.ToString()), context.CorrelationId.ToString());
    await _assertSendCountedAsync(instrumented);
  }

  [Test]
  public async Task SendAsync_GenericWithOptions_TracesAndCountsTheSendAsync() {
    using var instrumented = new Instrumented();

    var receipt = await instrumented.Dispatcher.SendAsync(new ObservedCommand(Guid.CreateVersion7()), new DispatchOptions());

    await _assertSpanAsync(instrumented.SpanFor("Dispatch ObservedCommand", receipt.MessageId.ToString()));
    await _assertSendCountedAsync(instrumented);
  }

  /// <summary>A failed send is counted once as an error, tagged with what failed, and rethrown.</summary>
  [Test]
  [Arguments("context")]
  [Arguments("context+options")]
  [Arguments("generic")]
  [Arguments("generic+options")]
  public async Task SendAsync_ReceptorThrows_CountsTheErrorByExceptionTypeAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedFailingCommand(Guid.CreateVersion7());

    Func<Task> send = overload switch {
      "context" => () => instrumented.Dispatcher.SendAsync(message, MessageContext.New()),
      "context+options" => () => instrumented.Dispatcher.SendAsync(message, MessageContext.New(), new DispatchOptions()),
      "generic" => () => instrumented.Dispatcher.SendAsync(message),
      _ => () => instrumented.Dispatcher.SendAsync(message, new DispatchOptions())
    };

    await Assert.That(send).ThrowsExactly<TimeoutException>();
    await Assert.That(instrumented.Counted("whizbang.dispatcher.errors", "error_type", nameof(TimeoutException))).IsEqualTo(1);
    await Assert.That(instrumented.Counted("whizbang.dispatcher.messages_dispatched", "pattern", "send")).IsEqualTo(0)
      .Because("a send that failed was not dispatched");
  }

  [Test]
  [Arguments("generic")]
  [Arguments("object")]
  [Arguments("generic+context")]
  [Arguments("object+options")]
  public async Task LocalInvokeAsync_WithResult_TracesTheInvocationAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedCommand(Guid.CreateVersion7());

    var result = overload switch {
      "generic" => await instrumented.Dispatcher.LocalInvokeAsync<ObservedCommand, ObservedResult>(message),
      "object" => await instrumented.Dispatcher.LocalInvokeAsync<ObservedResult>(message),
      "generic+context" => await instrumented.Dispatcher.LocalInvokeAsync<ObservedCommand, ObservedResult>(message, MessageContext.New()),
      _ => await instrumented.Dispatcher.LocalInvokeAsync<ObservedResult>(message, new DispatchOptions())
    };

    await Assert.That(result.Id).IsEqualTo(message.Id);
    await _assertSpanAsync(instrumented.SpanFor("Dispatch ObservedCommand"));
  }

  [Test]
  [Arguments("generic")]
  [Arguments("object+options")]
  public async Task LocalInvokeWithReceiptAsync_TracesTheInvocationAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedCommand(Guid.CreateVersion7());

    var invoked = overload == "generic"
      ? await instrumented.Dispatcher.LocalInvokeWithReceiptAsync<ObservedCommand, ObservedResult>(message)
      : await instrumented.Dispatcher.LocalInvokeWithReceiptAsync<ObservedResult>(message, new DispatchOptions());

    await Assert.That(invoked.Value.Id).IsEqualTo(message.Id);
    await _assertSpanAsync(instrumented.SpanFor("Dispatch ObservedCommand", invoked.Receipt.MessageId.ToString()));
  }

  /// <summary>
  /// The time in the receptor a send or a local invoke runs is recorded once per invocation, tagged by the handled
  /// message's type (#3500), on every path that awaits the receptor.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  [Test]
  [Arguments("send")]
  [Arguments("send+context")]
  [Arguments("local-generic")]
  [Arguments("local-object")]
  [Arguments("local-generic+context")]
  [Arguments("local-object+options")]
  [Arguments("local-void-of-result")]
  [Arguments("local-void-of-result+options")]
  public async Task ReceptorInvoked_ItsTimeIsRecordedOnce_TaggedByMessageTypeAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedCommand(Guid.CreateVersion7());

    switch (overload) {
      case "send": await instrumented.Dispatcher.SendAsync(message); break;
      case "send+context": await instrumented.Dispatcher.SendAsync(message, MessageContext.New()); break;
      case "local-generic": await instrumented.Dispatcher.LocalInvokeAsync<ObservedCommand, ObservedResult>(message); break;
      case "local-object": await instrumented.Dispatcher.LocalInvokeAsync<ObservedResult>(message); break;
      case "local-generic+context": await instrumented.Dispatcher.LocalInvokeAsync<ObservedCommand, ObservedResult>(message, MessageContext.New()); break;
      case "local-object+options": await instrumented.Dispatcher.LocalInvokeAsync<ObservedResult>(message, new DispatchOptions()); break;
      case "local-void-of-result": await instrumented.Dispatcher.LocalInvokeAsync((object)message, MessageContext.New()); break;
      default: await instrumented.Dispatcher.LocalInvokeAsync((object)message, new DispatchOptions()); break;
    }

    await _assertReceptorTimedOnceAsync(instrumented, nameof(ObservedCommand));
  }

  [Test]
  [Arguments("send")]
  [Arguments("local-generic+context")]
  [Arguments("local-object+options")]
  public async Task VoidReceptorInvoked_ItsTimeIsRecordedOnceAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedVoidCommand(Guid.CreateVersion7());

    switch (overload) {
      case "send": await instrumented.Dispatcher.SendAsync(message); break;
      case "local-generic+context": await instrumented.Dispatcher.LocalInvokeAsync<ObservedVoidCommand>(message, MessageContext.New()); break;
      default: await instrumented.Dispatcher.LocalInvokeAsync((object)message, new DispatchOptions()); break;
    }

    await _assertReceptorTimedOnceAsync(instrumented, nameof(ObservedVoidCommand));
  }

  [Test]
  [Arguments("send")]
  [Arguments("local-generic")]
  [Arguments("local-object")]
  [Arguments("local-object+options")]
  public async Task SyncReceptorInvoked_ItsTimeIsRecordedOnceAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedSyncCommand(Guid.CreateVersion7());

    switch (overload) {
      case "send": await instrumented.Dispatcher.SendAsync(message); break;
      case "local-generic": await instrumented.Dispatcher.LocalInvokeAsync(message); break;
      case "local-object": await instrumented.Dispatcher.LocalInvokeAsync((object)message, MessageContext.New()); break;
      default: await instrumented.Dispatcher.LocalInvokeAsync((object)message, new DispatchOptions()); break;
    }

    await _assertReceptorTimedOnceAsync(instrumented, nameof(ObservedSyncCommand));
  }

  /// <summary>
  /// The allocation-free path of a void local invoke hands the caller the receptor's own task without awaiting it, so
  /// it has no moment at which to record the receptor's time, and records none. It records no
  /// <c>local_invoke.duration</c> either. Timing it would take an awaiting state machine on the one path kept free of
  /// them.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  [Test]
  [Arguments("object+context")]
  [Arguments("generic")]
  public async Task VoidLocalInvoke_OnTheAllocationFreePath_RecordsNoReceptorTimeAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedVoidCommand(Guid.CreateVersion7());

    if (overload == "generic") {
      await instrumented.Dispatcher.LocalInvokeAsync(message);
    } else {
      await instrumented.Dispatcher.LocalInvokeAsync((object)message, MessageContext.New());
    }

    await Assert.That(instrumented.Metrics.GetByName("whizbang.dispatcher.receptor.duration")).IsEmpty();
    await Assert.That(instrumented.Metrics.GetByName("whizbang.dispatcher.local_invoke.duration")).IsEmpty();
  }

  /// <summary>A receptor that throws is counted on the error counter and records no receptor time.</summary>
  [Test]
  public async Task ReceptorThrows_RecordsNoReceptorTimeAsync() {
    using var instrumented = new Instrumented();

    await Assert.That(async () => await instrumented.Dispatcher.SendAsync(new ObservedFailingCommand(Guid.CreateVersion7())))
      .ThrowsExactly<TimeoutException>();

    await Assert.That(instrumented.Metrics.GetByName("whizbang.dispatcher.receptor.duration")).IsEmpty();
  }

  /// <summary>What a receptor returns is one cascade, and the number of messages extracted from it is recorded (#3500).</summary>
  [Test]
  [Arguments("local")]
  [Arguments("send")]
  public async Task ResultWithTwoEvents_RecordsACascadeOfTwoAsync(string overload) {
    using var instrumented = new Instrumented();
    var message = new ObservedCascadingCommand(Guid.CreateVersion7());

    if (overload == "local") {
      await instrumented.Dispatcher.LocalInvokeAsync((object)message, MessageContext.New());
    } else {
      await instrumented.Dispatcher.SendAsync(message, MessageContext.New());
    }

    var counts = instrumented.Metrics.GetByName("whizbang.dispatcher.cascade.event_count");
    await Assert.That(counts.ConvertAll(static m => m.Value)).IsEquivalentTo([2d]);
    await Assert.That(counts[0].Tags).IsEmpty();
  }

  /// <summary>A result that holds no message is not a cascade: nothing is recorded for it.</summary>
  [Test]
  public async Task ResultWithNoMessage_RecordsNoCascadeAsync() {
    using var instrumented = new Instrumented();

    await instrumented.Dispatcher.SendAsync(new ObservedCommand(Guid.CreateVersion7()), MessageContext.New());

    await Assert.That(instrumented.Metrics.GetByName("whizbang.dispatcher.cascade.event_count")).IsEmpty();
  }

  private static async Task _assertReceptorTimedOnceAsync(Instrumented instrumented, string messageType) {
    var times = instrumented.Metrics.GetByName("whizbang.dispatcher.receptor.duration");
    await Assert.That(times.Count).IsEqualTo(1);
    await Assert.That(times[0].Value).IsGreaterThanOrEqualTo(0d);
    await Assert.That(times[0].Tags).IsEquivalentTo(new Dictionary<string, string> { ["message_type"] = messageType });
    await Assert.That(instrumented.Instruments.ReceptorDuration.Unit).IsEqualTo("ms");
  }
}
