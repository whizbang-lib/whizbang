// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3052: an answer naming streams its origin purged lets the receiver record its deficits there as losses repair cannot
/// change: each marked row is reported once, as a warning naming the stream, and is then no longer asked for. Nothing
/// else is marked, and a mark that fails is logged and leaves repair asking on its own schedule.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/RedeliveryReconciliation.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
[Category("Messaging")]
public class RedeliveryReconcilerPurgedTests {
  private const string TYPE = "Contracts.Entries.Appended, Contracts";
  private static readonly DateTimeOffset _now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

  private sealed class MarkingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public List<(Guid Origin, Guid[] Streams, DateTimeOffset Now)> Calls { get; } = [];
    public List<IntegrityRepairLedger.DivergenceKey> Marks { get; } = [];
    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> IntegrityMarkPurgedStreamsUnhealableAsync(
        Guid originServiceId, IReadOnlyList<Guid> streamIds, DateTimeOffset now, CancellationToken cancellationToken = default) {
      Calls.Add((originServiceId, [.. streamIds], now));
      return Failure is not null
        ? Task.FromException<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>(Failure)
        : Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>(Marks);
    }
  }

  private sealed class CapturingLogger : ILogger {
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception), exception));
  }

  private static RedeliveryComposite _answer(Guid origin, List<Guid>? purged) => new() {
    StreamId = TrackedGuid.New().Value,
    OriginServiceId = origin,
    InnerCommitSequences = [],
    PurgedStreamIds = purged,
  };

  private static ServiceProvider _services(MarkingCoordinator? coordinator) {
    var services = new ServiceCollection();
    if (coordinator is not null) {
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingAPurgedStream_MarksItsRows_AndReportsEachOnceAsync() {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var coordinator = new MarkingCoordinator();
    coordinator.Marks.Add(new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, stream));
    await using var services = _services(coordinator);
    var logger = new CapturingLogger();

    var result = await RedeliveryReconciler.ReconcileAsync(_answer(origin, [stream]), [], services, logger, _now);

    await Assert.That(result).IsEqualTo(RedeliveryReconciliation.None).Because("the answer carried no event to reconcile");
    await Assert.That(coordinator.Calls.Single()).IsEqualTo((origin, coordinator.Calls.Single().Streams, _now));
    await Assert.That(coordinator.Calls.Single().Streams).IsEquivalentTo([stream]);
    var warning = logger.Entries.Single();
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning).Because("a recorded loss is reported where an operator sees it");
    await Assert.That(warning.Message).Contains(stream.ToString()).And.Contains(TYPE).And.Contains(origin.ToString()).And.Contains("purged");
  }

  [Test]
  public async Task Reconcile_RowsMarked_AreCountedAsUnhealable_WhereMetricsAreRegisteredAsync() {
    var origin = TrackedGuid.New().Value;
    var (first, second) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var coordinator = new MarkingCoordinator();
    coordinator.Marks.Add(new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, first));
    coordinator.Marks.Add(new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, second));
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new Whizbang.Core.Observability.WhizbangMetrics(
      meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    var services = new ServiceCollection();
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    services.AddSingleton(metrics);
    await using var provider = services.BuildServiceProvider();

    _ = await RedeliveryReconciler.ReconcileAsync(_answer(origin, [first, second]), [], provider, new CapturingLogger(), _now);

    await Assert.That(Whizbang.Core.Tests.Observability.ProbeMeterReader.ReadTotal(
        metrics.RepairsUnhealable.Meter, "whizbang.stream_integrity.repairs_unhealable")).IsEqualTo(2L)
      .Because("each row the origin's purge marked is a bucket repair cannot change, counted once");
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingAPurgedStreamWhoseRowsAreAlreadyMarked_ReportsNothingAsync() {
    var coordinator = new MarkingCoordinator();
    await using var services = _services(coordinator);
    var logger = new CapturingLogger();

    _ = await RedeliveryReconciler.ReconcileAsync(_answer(TrackedGuid.New().Value, [TrackedGuid.New().Value]), [], services, logger, _now);

    await Assert.That(coordinator.Calls.Count).IsEqualTo(1);
    await Assert.That(logger.Entries).IsEmpty().Because("each row is reported once, when it is marked");
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingNoPurgedStream_OrWithoutAnOrigin_OrACoordinator_MarksNothingAsync() {
    var coordinator = new MarkingCoordinator();
    await using var services = _services(coordinator);
    await using var bare = _services(null);
    var logger = new CapturingLogger();

    _ = await RedeliveryReconciler.ReconcileAsync(_answer(TrackedGuid.New().Value, null), [], services, logger, _now);
    _ = await RedeliveryReconciler.ReconcileAsync(_answer(TrackedGuid.New().Value, []), [], services, logger, _now);
    _ = await RedeliveryReconciler.ReconcileAsync(_answer(Guid.Empty, [TrackedGuid.New().Value]), [], services, logger, _now);
    _ = await RedeliveryReconciler.ReconcileAsync(_answer(TrackedGuid.New().Value, [TrackedGuid.New().Value]), [], bare, logger, _now);

    await Assert.That(coordinator.Calls).IsEmpty();
    await Assert.That(logger.Entries).IsEmpty();
  }

  [Test]
  public async Task Reconcile_MarkingFails_LogsWhatFailed_AndCancellationPropagatesAsync() {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var failing = new MarkingCoordinator { Failure = new InvalidOperationException("ledger unavailable") };
    await using var services = _services(failing);
    var logger = new CapturingLogger();

    _ = await RedeliveryReconciler.ReconcileAsync(_answer(origin, [stream]), [], services, logger, _now);

    var warning = logger.Entries.Single();
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning.Message).Contains(origin.ToString()).And.Contains(stream.ToString());
    await Assert.That(warning.Exception).IsTypeOf<InvalidOperationException>();

    await using var canceled = _services(new MarkingCoordinator { Failure = new OperationCanceledException() });
    await Assert.That(async () => await RedeliveryReconciler.ReconcileAsync(_answer(origin, [stream]), [], canceled, logger, _now))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task PurgedStreamIds_RoundTripsOnTheWire_AndIsAbsentFromAnOlderOriginsBundleAsync() {
    var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(RedeliveryComposite));
    var stream = TrackedGuid.New().Value;

    var read = (RedeliveryComposite)JsonSerializer.Deserialize(JsonSerializer.Serialize(_answer(TrackedGuid.New().Value, [stream]), typeInfo), typeInfo)!;
    var olderNode = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(_answer(TrackedGuid.New().Value, null), typeInfo))!.AsObject();
    _ = olderNode.Remove("PurgedStreamIds");
    _ = olderNode.Remove("purgedStreamIds");
    var olderJson = olderNode.ToJsonString();
    var older = (RedeliveryComposite)JsonSerializer.Deserialize(olderJson, typeInfo)!;

    await Assert.That(read.PurgedStreamIds).IsEquivalentTo([stream]);
    await Assert.That(olderJson).DoesNotContain("urgedStreamIds").Because("precondition: the bundle of an origin that predates the field");
    await Assert.That(older.PurgedStreamIds).IsNull().Because("an older origin's bundle names nothing, and marks nothing");
  }
}
