// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Every store that refuses a message as a derived-id collision says so in-band, with a notice on the same connection
/// (#2832), the way a fenced write does: no extra statement, and no change to any function's result. The coordinator
/// watches each call that can refuse one, counts every refusal on <c>whizbang.derived_ids.collisions</c> by the store that
/// refused it, logs it at Warning, and knows which ids were refused so they are never counted as deduplicated.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DerivedIdCollisionNotices.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
public class DerivedIdCollisionNoticesTests {
  private static readonly Guid _id = Guid.Parse("0199f0a1-0000-7000-8000-000000000001");

  private static string _notice(string store, Guid id) =>
    $"{DerivedIdCollisionNotices.PREFIX}{store} {id}: Derived id {id} is already stored for another emission: stored A (derivation 1), refused B (derivation 2).";

  [Test]
  [Arguments("outbox")]
  [Arguments("event_store")]
  [Arguments("inbox")]
  [Arguments("inbox_event_store")]
  public async Task TryRead_ARefusalNotice_NamesTheStoreAndTheIdAsync(string store) {
    var read = DerivedIdCollisionNotices.TryRead(_notice(store, _id), out var site, out var id);

    await Assert.That(read).IsTrue();
    await Assert.That(site).IsEqualTo(store);
    await Assert.That(id).IsEqualTo(_id);
  }

  [Test]
  [Arguments(null)]
  [Arguments("whizbang.fenced")]
  [Arguments("whizbang.derived_id_collision outbox")]
  [Arguments("whizbang.derived_id_collision outbox 42")]
  [Arguments("whizbang.derived_id_collision outbox not-a-guid-not-a-guid-not-a-guid-xxxx: text")]
  [Arguments("whizbang.derived_id_collision  0199f0a1-0000-7000-8000-000000000001: no store")]
  public async Task TryRead_AnythingElse_IsNotARefusalAsync(string? text) {
    var read = DerivedIdCollisionNotices.TryRead(text, out var site, out var id);

    await Assert.That(read).IsFalse();
    await Assert.That(site).IsEqualTo(string.Empty);
    await Assert.That(id).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task AScope_CountsEachRefusalByStore_LogsItAtWarning_AndKnowsTheIdsAsync() {
    var metrics = _metrics();
    using var observer = new CollisionObserver(metrics);
    var logger = new WarningLogger();
    var second = Guid.Parse("0199f0a1-0000-7000-8000-000000000002");

    using (var scope = DerivedIdCollisionNotices.Watch(new NpgsqlConnection(), metrics, logger)) {
      scope.Observe(_notice("outbox", _id));
      scope.Observe("whizbang.fenced");
      scope.Observe(_notice("inbox", second));
      await Assert.That(scope.RefusedIds).IsEquivalentTo(new[] { _id, second });
    }

    await Assert.That(observer.ByStore()).IsEquivalentTo(new[] { ("inbox", 1L), ("outbox", 1L) })
      .Because("every refusal is the operator's signal that two emissions derived one id");
    await Assert.That(logger.Warnings).Count().IsEqualTo(2);
    await Assert.That(logger.Warnings[0]).Contains(_id.ToString());
  }

  [Test]
  public async Task AScope_WithoutMetricsOrLogger_StillKnowsTheIdsAsync() {
    using var scope = DerivedIdCollisionNotices.Watch(new NpgsqlConnection(), metrics: null, logger: null);

    scope.Observe(_notice("event_store", _id));

    await Assert.That(scope.RefusedIds).IsEquivalentTo(new[] { _id });
  }

  [Test]
  public async Task AScope_IsDisposedOnce_AndCountsOnceAsync() {
    var metrics = _metrics();
    using var observer = new CollisionObserver(metrics);
    var scope = DerivedIdCollisionNotices.Watch(new NpgsqlConnection(), metrics, logger: null);
    scope.Observe(_notice("outbox", _id));

    scope.Dispose();
    scope.Dispose();

    await Assert.That(observer.ByStore()).IsEquivalentTo(new[] { ("outbox", 1L) });
  }

  private static WorkCoordinatorMetrics _metrics() => new(new WhizbangMetrics(
    meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  private sealed class WarningLogger : ILogger {
    public List<string> Warnings { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        Warnings.Add(formatter(state, exception));
      }
    }
  }

  /// <summary>Reads the collision counter's running totals per store.</summary>
  internal sealed class CollisionObserver : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly List<(long Value, string? Store)> _cells = [];

    public CollisionObserver(WorkCoordinatorMetrics metrics) {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.DerivedIdCollisions.Meter) && instrument.Name == "whizbang.derived_ids.collisions") {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        string? store = null;
        foreach (var tag in tags) {
          if (tag.Key == WorkCoordinatorMetrics.STORE_TAG) {
            store = tag.Value as string;
          }
        }
        lock (_cells) { _cells.Add((value, store)); }
      });
      _listener.Start();
    }

    public List<(string, long)> ByStore() {
      lock (_cells) { _cells.Clear(); }
      _listener.RecordObservableInstruments();
      lock (_cells) {
        return [.. _cells.Where(c => c.Value > 0).Select(c => (c.Store ?? "", c.Value)).OrderBy(c => c.Item1, StringComparer.Ordinal)];
      }
    }

    public void Dispose() => _listener.Dispose();
  }
}
