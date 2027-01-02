// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Observability;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Every saga instrument is recorded by the operation its description names (#3500): a run initiated, a run that
/// reached its end, a fail fast, the books closed (duration and item counts), a hook that ran, an item reset. Each
/// test drives the saga service and reads the measurement through a listener, by name, unit and tags.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Observability/SagaMetrics.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaMetricsRecordingTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Initiate_CountsTheRun_TaggedBySagaNameAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await fx.Service.InitiateSagaAsync(ctx, ["a", "b"], null, CancellationToken.None);

    await Assert.That(fx.Counted("whizbang.sagas.initiated")).IsEquivalentTo([(1d, $"saga_name={fx.Service.Name}")]);
  }

  [Test]
  public async Task Completion_ThatWinsTheRun_IsCountedOnce_TaggedByItsFinalStatusAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await fx.Service.InitiateSagaAsync(ctx, ["a", "b", "c"], null, CancellationToken.None);

    var won = await fx.Service.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "c", 2, 1, 3, CancellationToken.None);
    var again = await fx.Service.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "c", 2, 1, 3, CancellationToken.None);

    await Assert.That((won, again)).IsEqualTo((true, false));
    await Assert.That(fx.Counted("whizbang.sagas.completed"))
      .IsEquivalentTo([(1d, $"final_status=CompletedWithFailures,saga_name={fx.Service.Name}")])
      .Because("a run is counted by the completion that won its finality claim, not by one that found it decided");
    await Assert.That(fx.Counted("whizbang.sagas.failed")).IsEmpty();
  }

  [Test]
  public async Task FailFast_ThatWinsTheRun_IsCountedAsFailed_NotAsCompletedAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await fx.Service.InitiateSagaAsync(ctx, ["a", "b"], null, CancellationToken.None);

    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Failed, "a", 0, 1, 2, CancellationToken.None);

    await Assert.That(fx.Counted("whizbang.sagas.failed")).IsEquivalentTo([(1d, $"saga_name={fx.Service.Name}")]);
    await Assert.That(fx.Counted("whizbang.sagas.completed")).IsEmpty();
  }

  /// <summary>
  /// A completion that finds the run already ended by a cancel counts nothing: the cancel decided the run.
  /// </summary>
  [Test]
  public async Task Completion_AfterACancel_CountsNothingAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await fx.Service.CancelSagaAsync(ctx, "stop", CancellationToken.None);

    var won = await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(won).IsFalse();
    await Assert.That(fx.Counted("whizbang.sagas.completed")).IsEmpty();
    await Assert.That(fx.Counted("whizbang.sagas.failed")).IsEmpty();
  }

  /// <summary>
  /// An ending handed to the completion that is neither a completion nor a fail fast wins the claim and is counted as
  /// neither.
  /// </summary>
  [Test]
  public async Task Completion_WithAnEndingThatIsNeither_CountsNeitherAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Canceled, null, 0, 0, 1, CancellationToken.None);

    await Assert.That(fx.Counted("whizbang.sagas.completed")).IsEmpty();
    await Assert.That(fx.Counted("whizbang.sagas.failed")).IsEmpty();
  }

  [Test]
  public async Task ClosingTheBooks_RecordsTheRunsDurationAndItemCountsAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await fx.Service.InitiateSagaAsync(ctx, ["a", "b", "c"], null, CancellationToken.None);
    fx.Clock.Advance(TimeSpan.FromSeconds(90));

    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "c", 2, 1, 3, CancellationToken.None);
    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "c", 2, 1, 3, CancellationToken.None);

    var duration = fx.Recorded("whizbang.sagas.duration");
    await Assert.That(duration).IsEquivalentTo([(90d, $"final_status=CompletedWithFailures,saga_name={fx.Service.Name}")])
      .Because("the duration runs from the run's initiation to its ending, in seconds, and is recorded once, as its books close");
    await Assert.That(fx.UnitOf("whizbang.sagas.duration")).IsEqualTo("s");
    await Assert.That(fx.Recorded("whizbang.sagas.items_completed")).IsEquivalentTo([(2d, $"saga_name={fx.Service.Name}")]);
    await Assert.That(fx.Recorded("whizbang.sagas.items_failed")).IsEquivalentTo([(1d, $"saga_name={fx.Service.Name}")]);
  }

  /// <summary>
  /// A run whose initiation time nobody recorded (this instance never tracked it and no projection says) has no
  /// duration to record; its item counts are still recorded.
  /// </summary>
  [Test]
  public async Task ClosingTheBooks_InitiationTimeUnknown_RecordsTheItemCountsAndNoDurationAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(fx.Recorded("whizbang.sagas.duration")).IsEmpty();
    await Assert.That(fx.Recorded("whizbang.sagas.items_completed")).IsEquivalentTo([(1d, $"saga_name={fx.Service.Name}")]);
    await Assert.That(fx.Recorded("whizbang.sagas.items_failed")).IsEquivalentTo([(0d, $"saga_name={fx.Service.Name}")]);
  }

  [Test]
  public async Task Hook_ThatRuns_IsCountedAsCompleted_TaggedBySagaAndHookAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    var ran = await fx.Service.TryRunHookAsync(ctx, null, "Reindex", null, static _ => Task.CompletedTask, CancellationToken.None);

    await Assert.That(ran).IsTrue();
    await Assert.That(fx.Counted("whizbang.sagas.hooks_completed"))
      .IsEquivalentTo([(1d, $"hook_name=Reindex,saga_name={fx.Service.Name}")]);
    await Assert.That(fx.Counted("whizbang.sagas.hooks_failed")).IsEmpty();
  }

  [Test]
  public async Task Hook_ThatThrows_IsCountedAsFailed_AndStillThrowsAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await Assert.That(() => fx.Service.TryRunHookAsync(ctx, null, "Reindex", null,
      static _ => throw new InvalidOperationException("boom"), CancellationToken.None)).ThrowsExactly<InvalidOperationException>();

    await Assert.That(fx.Counted("whizbang.sagas.hooks_failed"))
      .IsEquivalentTo([(1d, $"hook_name=Reindex,saga_name={fx.Service.Name}")]);
    await Assert.That(fx.Counted("whizbang.sagas.hooks_completed")).IsEmpty();
  }

  [Test]
  public async Task ResetItem_IsCounted_TaggedBySagaNameAsync() {
    using var fx = new Fixture();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);

    await fx.Service.ResetItemAsync(ctx, "a", SagaItemState.Failed, CancellationToken.None);

    await Assert.That(fx.Counted("whizbang.sagas.items_reset")).IsEquivalentTo([(1d, $"saga_name={fx.Service.Name}")]);
  }

  /// <summary>A service built without the host's metrics runs every one of these operations and records nothing.</summary>
  [Test]
  public async Task NoMetrics_EveryOperationStillRunsAsync() {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var svc = new ClosingSagaService($"Unmetered-{Guid.CreateVersion7():N}", emitter, null, null, new SagaOptions { TimeProvider = clock }, null);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.ResetItemAsync(ctx, "a", SagaItemState.Failed, CancellationToken.None);
    var ran = await svc.TryRunHookAsync(ctx, null, "Reindex", null, static _ => Task.CompletedTask, CancellationToken.None);
    await Assert.That(() => svc.TryRunHookAsync(ctx, null, "Broken", null,
      static _ => throw new InvalidOperationException("boom"), CancellationToken.None)).ThrowsExactly<InvalidOperationException>();
    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That((ran, won)).IsEqualTo((true, true));
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>A saga service over its own meter, and a listener that reads only that meter.</summary>
  private sealed class Fixture : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly List<(string Name, double Value, string Tags)> _recorded = [];
    private readonly Dictionary<string, string?> _units = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public Fixture() {
      Clock = new ManualClock(_start);
      var meterFactory = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
      var metrics = new SagaMetrics(new WhizbangMetrics(meterFactory: meterFactory));
      var meter = metrics.SagasInitiated.Meter;
      Service = new ClosingSagaService($"Metered-{Guid.CreateVersion7():N}", new ClaimTableEmitter(new ClaimTable(Clock)), null, null,
        new SagaOptions { TimeProvider = Clock, Metrics = metrics }, null);
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, meter)) {
          lock (_lock) {
            _units[instrument.Name] = instrument.Unit;
          }
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => _add(i.Name, v, tags));
      _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => _add(i.Name, v, tags));
      _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => _add(i.Name, v, tags));
      _listener.Start();
    }

    public ClosingSagaService Service { get; }

    public ManualClock Clock { get; }

    public string? UnitOf(string name) {
      lock (_lock) {
        return _units[name];
      }
    }

    /// <summary>What a histogram recorded: each value with its tags, sorted by key.</summary>
    public List<(double Value, string Tags)> Recorded(string name) {
      lock (_lock) {
        return [.. _recorded.Where(r => r.Name == name).Select(static r => (r.Value, r.Tags))];
      }
    }

    /// <summary>What a counter holds at collection: each tagged series that counted anything.</summary>
    public List<(double Value, string Tags)> Counted(string name) {
      int from;
      lock (_lock) {
        from = _recorded.Count;
      }
      _listener.RecordObservableInstruments();
      lock (_lock) {
        return [.. _recorded.Skip(from).Where(r => r.Name == name && r.Value != 0).Select(static r => (r.Value, r.Tags))];
      }
    }

    private void _add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
      var pairs = new List<string>();
      foreach (var tag in tags) {
        pairs.Add($"{tag.Key}={tag.Value}");
      }
      pairs.Sort(StringComparer.Ordinal);
      lock (_lock) {
        _recorded.Add((name, value, string.Join(',', pairs)));
      }
    }

    public void Dispose() => _listener.Dispose();
  }
}
