// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3155: a perspective claim that runs without its stream-order indexes still claims in the stream's order, and is not
/// silent about it: the claim raises <see cref="PerspectiveClaimIndexNotices.UNINDEXED"/>, the coordinator counts every
/// such claim on <c>whizbang.work_coordinator.perspective_claims_unindexed</c> and warns the first time.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveClaimIndexNotices.cs</code-under-test>
[Category("Shard5")]
public class PerspectiveClaimIndexNoticesTests : EFCoreTestBase {
  private const string COUNTER = "whizbang.work_coordinator.perspective_claims_unindexed";
  private static readonly Guid _instance = new("00000000-0000-0000-0000-0000000031a5");

  [Test]
  public async Task AClaimWithoutTheIndexes_IsCountedEachTime_AndWarnedOnceAsync() {
    await using var conn = await _openAsync();
    var metrics = _metrics();
    using var observer = new CounterObserver(metrics, COUNTER);
    var logger = new CaptureLogger();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(), logger, metrics);
    var request = new ClaimWorkRequest(_instance, "test", "test-host", 1, MaxStreams: 10);

    _ = await coordinator.ClaimWorkAsync(request);
    await _queueAsync(conn);
    _ = await coordinator.ClaimWorkAsync(request);

    await Assert.That(observer.Total()).IsEqualTo(2L).Because("each claim that ran without the indexes is counted");
    await Assert.That(logger.Warnings()).IsEqualTo(1).Because("the warning is written once, not per claim");
  }

  [Test]
  public async Task WithoutMetrics_EveryClaimWithoutTheIndexes_IsWarnedAsync() {
    await using var conn = await _openAsync();
    var logger = new CaptureLogger();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(), logger);
    var request = new ClaimWorkRequest(_instance, "test", "test-host", 1, MaxStreams: 10);

    _ = await coordinator.ClaimWorkAsync(request);
    await _queueAsync(conn);
    _ = await coordinator.ClaimWorkAsync(request);

    await Assert.That(logger.Warnings()).IsEqualTo(2).Because("with nothing to remember the first by, each is warned");
  }

  [Test]
  public async Task WithTheIndexesBuilt_AClaimIsNeitherCountedNorWarnedAsync() {
    await using (var scope = new ServiceCollection().AddScoped(_ => CreateDbContext()).BuildServiceProvider().CreateAsyncScope()) {
      await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    var metrics = _metrics();
    using var observer = new CounterObserver(metrics, COUNTER);
    var logger = new CaptureLogger();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(), logger, metrics);

    _ = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(_instance, "test", "test-host", 1, MaxStreams: 10));

    await Assert.That(observer.Total()).IsEqualTo(0L);
    await Assert.That(logger.Warnings()).IsEqualTo(0);
  }

  [Test]
  public async Task TheScope_CountsOnlyTheUnindexedNotice_AndReportsOncePerCallAsync() {
    await using var conn = await _openAsync();
    var metrics = _metrics();
    using var observer = new CounterObserver(metrics, COUNTER);

    using (PerspectiveClaimIndexNotices.Watch(conn, metrics, null)) {
      await _raiseAsync(conn, "whizbang.some_other_notice");
    }
    var afterOther = observer.Total();
    using (PerspectiveClaimIndexNotices.Watch(conn, metrics, null)) {
      // One claim can run the acquisition once; a notice raised twice in one call is still one claim.
      await _raiseAsync(conn, PerspectiveClaimIndexNotices.UNINDEXED);
      await _raiseAsync(conn, PerspectiveClaimIndexNotices.UNINDEXED);
    }

    await Assert.That(afterOther).IsEqualTo(0L).Because("another notice is not this one");
    await Assert.That(observer.Total()).IsEqualTo(1L);
    await Assert.That(() => PerspectiveClaimIndexNotices.Watch(null!, metrics, null)).Throws<ArgumentNullException>();
  }

  // --- helpers --------------------------------------------------------------------------------------

  private static async Task _raiseAsync(NpgsqlConnection conn, string message) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"DO $$ BEGIN RAISE NOTICE '{message}'; END $$";
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await _queueAsync(connection);
    return connection;
  }

  /// <summary>
  /// Queues one unleased perspective event, so the next claim has work it could take now and runs its perspective
  /// acquisition (a claim with nothing due ends before it).
  /// </summary>
  private static async Task _queueAsync(NpgsqlConnection connection) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, stream_version)
      VALUES (@w, @s, 'Notices.Perspective', @e, compute_partition(@s, 10000), 0, 0, clock_timestamp() - INTERVAL '1 minute', 1)
      """;
    cmd.Parameters.AddWithValue("w", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("s", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("e", (Guid)TrackedGuid.New());
    await cmd.ExecuteNonQueryAsync();
  }

  private static WorkCoordinatorMetrics _metrics() =>
    new(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

  private sealed class CaptureLogger : ILogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>> {
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_entries) { _entries.Add((logLevel, formatter(state, exception))); }
    }
    public int Warnings() {
      lock (_entries) { return _entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("stream-order indexes", StringComparison.Ordinal)); }
    }
  }

  /// <summary>Reads one passive counter's running total.</summary>
  private sealed class CounterObserver : IDisposable {
    private readonly MeterListener _listener = new();
    private long _total;

    public CounterObserver(WorkCoordinatorMetrics metrics, string name) {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CommitHandlerFallbacks.Meter) && instrument.Name == name) {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
      _listener.Start();
    }

    public long Total() {
      Interlocked.Exchange(ref _total, 0);
      _listener.RecordObservableInstruments();
      return Interlocked.Read(ref _total);
    }

    public void Dispose() => _listener.Dispose();
  }
}
