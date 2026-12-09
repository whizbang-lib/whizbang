// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A receptor handling that holds its outbox writes for a long time says so (#2782). Since #2653 a handling is one unit
/// of work: what its body sends is held until the body returns. A body that does long work therefore holds every write
/// for that whole time, and nothing reported it. At release, once per handling, a handling that held writes for longer
/// than the threshold (default 5 s) logs a warning naming the receptor, the handled message, how long it held and how
/// many writes it held, and pointing at the pattern for long work; and the hold is measured, so it can be alerted on.
/// Nothing else changes: the writes are still released together, or dropped together on a refusal.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/HeldWritesWatch.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CommandRefusal.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
[Category("Messaging")]
[Category("Lifecycle")]
public class HeldWritesWarningTests {
  private const LifecycleStage STAGE = LifecycleStage.PreInboxInline;
  private const string RECEPTOR = "SlowImportReceptor";
  private const string HOLD_DURATION = "whizbang.dispatcher.held_writes.duration";
  private const string LONG_HOLDS = "whizbang.dispatcher.held_writes.long_holds";

  private sealed record HeldProbe(string Value) : ICommand;

  [Test]
  public async Task InvokeAsync_BodyHoldsWritesPastTheDefaultThreshold_WarnsOnceNamingTheReceptorMessageDurationAndCountAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var strategy = new RecordingStrategy();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromSeconds(6), writes: 2));
    await using var provider = new ServiceCollection()
      .AddSingleton<TimeProvider>(time)
      .AddSingleton<IWorkCoordinatorStrategy>(strategy)
      .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new ListLoggerProvider(logs)))
      .BuildServiceProvider();
    var envelope = _envelope();

    await new ReceptorInvoker(registry, provider).InvokeAsync(envelope, STAGE);

    var warnings = logs.Where(l => l.Level == LogLevel.Warning).ToList();
    await Assert.That(warnings).Count().IsEqualTo(1)
      .Because("a handling that held its writes past the threshold says so once, when it releases them");
    await Assert.That(warnings[0].Message)
      .Contains(RECEPTOR).And.Contains(nameof(HeldProbe)).And.Contains(envelope.MessageId.Value.ToString())
      .And.Contains("2 outbox writes").And.Contains("6.0 s").And.Contains("one handling per item");
    await Assert.That(strategy.Queued).Count().IsEqualTo(2)
      .Because("the warning changes nothing: the held writes are still released together");
  }

  [Test]
  public async Task InvokeAsync_BodyHoldsWritesUnderTheThreshold_DoesNotWarnAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromSeconds(4), writes: 1));
    await using var provider = _provider(time, logs);

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).IsEmpty();
  }

  [Test]
  public async Task InvokeAsync_BodyHoldsNothingPastTheThreshold_DoesNotWarnAsync() {
    // A handling that held no writes delayed nothing, however long it ran.
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromMinutes(5), writes: 0));
    await using var provider = _provider(time, logs);

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).IsEmpty();
  }

  [Test]
  public async Task InvokeAsync_BodyRefusesAfterHoldingPastTheThreshold_DoesNotWarnAsync() {
    // A refusal drops what was held, so nothing was released late.
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(HeldProbe), RECEPTOR, (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(_outbox());
      time.Advance(TimeSpan.FromSeconds(30));
      throw new CommandRefusedException("c", "r");
    }));
    await using var provider = _provider(time, logs);

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).IsEmpty();
  }

  [Test]
  public async Task InvokeAsync_BodyFailsAfterHoldingPastTheThreshold_WarnsAsTheWritesAreStillReleasedAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, new ReceptorInfo(typeof(HeldProbe), RECEPTOR, (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(_outbox());
      time.Advance(TimeSpan.FromSeconds(30));
      throw new InvalidOperationException("boom");
    }));
    await using var provider = _provider(time, logs);

    await Assert.That(async () => await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE))
      .ThrowsExactly<InvalidOperationException>();

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task InvokeAsync_HoldReleasedIntoAnOuterUnitOfWork_StillWarnsForThisHandlingAsync() {
    // A worker that commits the handling with its own step (the inbox's pre-fanout hook) opens the outer unit of work.
    using var outer = DispatchOutboxCollector.BeginCollecting();
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromSeconds(6), writes: 1));
    await using var provider = new ServiceCollection()
      .AddSingleton<TimeProvider>(time)
      .AddLogging(builder => builder.AddProvider(new ListLoggerProvider(logs)))
      .BuildServiceProvider();

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).Count().IsEqualTo(1);
    await Assert.That(outer.Collector.Collected).Count().IsEqualTo(1);
  }

  [Test]
  public async Task InvokeAsync_ThresholdConfigured_WarnsPastItAsync() {
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromSeconds(2), writes: 1));
    await using var provider = _provider(time, logs,
      options => options.Guardrails.HeldWritesWarningThreshold = TimeSpan.FromSeconds(1));

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    var warnings = logs.Where(l => l.Level == LogLevel.Warning).ToList();
    await Assert.That(warnings).Count().IsEqualTo(1);
    await Assert.That(warnings[0].Message).Contains("past the 1.0 s warning threshold");
  }

  [Test]
  public async Task InvokeAsync_ThresholdZero_TurnsTheWarningOffButStillRecordsTheHoldAsync() {
    using var meters = new TestMeterFactory();
    var metrics = new DispatcherMetrics(new WhizbangMetrics(meters));
    using var listener = new MetricAssertionHelper(meters.CreatedMeters[0]);
    var time = new FakeTimeProvider();
    var logs = new List<(LogLevel Level, string Message)>();
    var registry = new StageRegistry().Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromHours(1), writes: 1));
    await using var provider = _provider(time, logs, options => options.Guardrails.HeldWritesWarningThreshold = TimeSpan.Zero,
      services => services.AddSingleton(metrics));

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(logs.Where(l => l.Level == LogLevel.Warning)).IsEmpty();
    await Assert.That(listener.GetByName(HOLD_DURATION)).Count().IsEqualTo(1);
    await Assert.That(listener.GetByName(LONG_HOLDS).Where(m => m.Value > 0)).IsEmpty();
  }

  [Test]
  public async Task InvokeAsync_HoldReleased_RecordsTheHoldAndCountsALongOneAsync() {
    using var meters = new TestMeterFactory();
    var metrics = new DispatcherMetrics(new WhizbangMetrics(meters));
    using var listener = new MetricAssertionHelper(meters.CreatedMeters[0]);
    var time = new FakeTimeProvider();
    var registry = new StageRegistry()
      .Add(STAGE, _holding(RECEPTOR, time, TimeSpan.FromSeconds(6), writes: 1))
      .Add(STAGE, _holding("QuickReceptor", time, TimeSpan.FromSeconds(1), writes: 1));
    await using var provider = new ServiceCollection()
      .AddSingleton<TimeProvider>(time)
      .AddSingleton(metrics)
      .AddSingleton<IWorkCoordinatorStrategy>(new RecordingStrategy())
      .BuildServiceProvider();

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    var holds = listener.GetByName(HOLD_DURATION);
    await Assert.That(holds.Select(h => (h.Tags["receptor"], h.Value)))
      .IsEquivalentTo([(RECEPTOR, 6000d), ("QuickReceptor", 1000d)]);
    await Assert.That(holds[0].Tags["message_type"]).IsEqualTo(nameof(HeldProbe));
    var longHolds = listener.GetByName(LONG_HOLDS).Where(m => m.Value > 0).ToList();
    await Assert.That(longHolds.Select(h => h.Tags["receptor"])).IsEquivalentTo([RECEPTOR])
      .Because("only the hold past the threshold is counted, so the count can be alerted on");
  }

  // ========================================
  // Helpers
  // ========================================

  private static ServiceProvider _provider(FakeTimeProvider time, List<(LogLevel Level, string Message)> logs,
      Action<WhizbangOptions>? configure = null, Action<IServiceCollection>? register = null) {
    var services = new ServiceCollection()
      .AddSingleton<TimeProvider>(time)
      .AddSingleton<IWorkCoordinatorStrategy>(new RecordingStrategy())
      .AddLogging(builder => builder.AddProvider(new ListLoggerProvider(logs)));
    if (configure is not null) {
      services.Configure(configure);
    }
    register?.Invoke(services);
    return services.BuildServiceProvider();
  }

  /// <summary>A receptor whose body queues <paramref name="writes"/> outbox writes, then works for <paramref name="works"/>.</summary>
  private static ReceptorInfo _holding(string id, FakeTimeProvider time, TimeSpan works, int writes) =>
    new(typeof(HeldProbe), id, (_, _, _, _, _) => {
      for (var i = 0; i < writes; i++) {
        DispatchOutboxCollector.Current!.Add(_outbox());
      }
      time.Advance(works);
      return ValueTask.FromResult<object?>(null);
    });

  private static MessageEnvelope<HeldProbe> _envelope() =>
    new() {
      MessageId = MessageId.New(),
      Payload = new HeldProbe("probe"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private static OutboxMessage _outbox() => new() {
    MessageId = (Guid)TrackedGuid.New(),
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
  };

  private sealed class StageRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public StageRegistry Add(LifecycleStage stage, ReceptorInfo receptor) {
      if (!_byStage.TryGetValue(stage, out var list)) {
        list = [];
        _byStage[stage] = list;
      }
      list.Add(receptor);
      return this;
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(HeldProbe) && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class ListLoggerProvider(List<(LogLevel Level, string Message)> sink) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(sink);

    public void Dispose() {
      // The sink belongs to the test.
    }

    private sealed class ListLogger(List<(LogLevel Level, string Message)> sink) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (sink) {
          sink.Add((logLevel, formatter(state, exception)));
        }
      }
    }
  }

  private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
    public List<OutboxMessage> Queued { get; } = [];
    public void QueueOutboxMessage(OutboxMessage message) => Queued.Add(message);
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] });
  }
}
