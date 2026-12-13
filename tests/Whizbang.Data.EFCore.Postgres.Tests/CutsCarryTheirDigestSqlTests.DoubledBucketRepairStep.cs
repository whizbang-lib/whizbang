// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3072: the maintenance step that carries the doubled-bucket walk on from the cursor the upgrade left and repairs what it
/// marked, a bounded number per cycle (<see cref="DoubledDigestBucketRepair"/>). It reports every bucket it repaired and
/// every one it refused, counts each outcome, and gauges what is left.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DoubledDigestBucketRepair.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DoubledDigestBucketRepairMaintenanceStep.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  [Test]
  public async Task TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync() {
    await using var conn = await _openAsync();
    var doubled = (Guid)TrackedGuid.New();
    var tampered = (Guid)TrackedGuid.New();
    var right = (Guid)TrackedGuid.New();
    await _emitAsync(conn, doubled, 2);
    await _emitAsync(conn, tampered, 3);
    await _emitAsync(conn, right, 2);
    await _sealAsync(conn, width: 2);
    var before = await _bucketAsync(conn, doubled);
    await _archiveAndRollOffAsync(conn, doubled, tampered, right);
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", tampered));
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", right));
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await _executeAsync(conn, "UPDATE wh_stream_digests SET digest_lo = digest_lo # 1 WHERE stream_id = @s", ("s", tampered));
    // The upgrade left its walk unfinished, as on a store too large to walk inside it; and a bucket marked by an earlier
    // pass has since been made right.
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'doubled_digest_scan_version'");
    await _executeAsync(conn,
      "UPDATE wh_settings SET setting_value = '00000000-0000-0000-0000-000000000000' WHERE setting_key = 'doubled_digest_scan_cursor'");
    await _executeAsync(conn, """
      INSERT INTO wh_doubled_digest_buckets (origin_service_id, scope_tenant, event_type, stream_id, marked_at)
      SELECT origin_service_id, scope_tenant, event_type, stream_id, NOW() - INTERVAL '1 day' FROM wh_stream_digests WHERE stream_id = @s
      """, ("s", right));
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var repairs = new List<(long Value, string? Outcome)>();
    var gauge = new List<(long Value, string? State)>();
    using var listener = _listen(factory, repairs, gauge);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var context = CreateDbContext();
    var services = new ServiceCollection().AddSingleton(context).AddSingleton(metrics)
      .AddSingleton(Options.Create(new StreamIntegrityOptions()));
    await using var provider = services.BuildServiceProvider();
    var logger = new StepLogger();
    var step = new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger);

    await step.RunAsync(provider, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(step.Name).IsEqualTo("doubled-digest-bucket-repair");
    var bucket = await _bucketAsync(conn, doubled);
    await Assert.That((bucket.Lo, bucket.Hi, bucket.Count)).IsEqualTo((before.Lo, before.Hi, before.Count))
      .Because("the cycle carried the walk on, marked the doubled bucket and repaired it");
    await Assert.That(repairs).IsEquivalentTo(new (long, string?)[] { (1L, "already-true"), (1L, "repaired"), (1L, "unrecognized") });
    await Assert.That(gauge).Contains((0L, "pending"));
    await Assert.That(gauge).Contains((1L, "refused")).Because("the refused bucket is still marked, and gauged");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains(doubled.ToString(), StringComparison.Ordinal)))
      .IsEqualTo(1).Because("each rewritten bucket is reported, with its stored and repaired values");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(tampered.ToString(), StringComparison.Ordinal)
        && e.Message.Contains("unrecognized", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a refused bucket is reported with the reason, never written");
    await Assert.That(logger.Entries.Any(e => e.Message.Contains(right.ToString(), StringComparison.Ordinal))).IsFalse()
      .Because("a bucket found already right is cleared without a report");
    await Assert.That(logger.Entries.Count(e => e.Message.Contains("marked 2", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the walk reports what it marked");
  }

  [Test]
  public async Task TheStep_WithNothingRegistered_RunsWithTheDefaultBounds_AndWithoutMetricsAsync() {
    await using var conn = await _openAsync();
    var doubled = (Guid)TrackedGuid.New();
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    var before = await _bucketAsync(conn, doubled);
    await _archiveAndRollOffAsync(conn, doubled);
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await _upgradeAsync(conn);
    await using var context = CreateDbContext();
    await using var provider = new ServiceCollection().AddSingleton(context).BuildServiceProvider();

    await new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(provider, CancellationToken.None);

    var bucket = await _bucketAsync(conn, doubled);
    await Assert.That((bucket.Lo, bucket.Hi, bucket.Count)).IsEqualTo((before.Lo, before.Hi, before.Count));
  }

  [Test]
  public async Task TheRepairDriver_RefusesWhatItCannotRunAsync() {
    await using var conn = await _openAsync();
    await Assert.That(async () => await DoubledDigestBucketRepair.RunAsync(null!, "\"public\"", 1, 1, null, null, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await DoubledDigestBucketRepair.RunAsync(conn, " ", 1, 1, null, null, CancellationToken.None))
      .Throws<ArgumentException>();
    await Assert.That(async () => await DoubledDigestBucketRepair.RunAsync(conn, "\"public\"", 0, 1, null, null, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await DoubledDigestBucketRepair.RunAsync(conn, "\"public\"", 1, 0, null, null, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new DoubledDigestBucketRepairMaintenanceStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext))
      .RunAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheDoubledBucketRepairStepAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<DoubledDigestBucketRepairMaintenanceStep>().Count())
      .IsEqualTo(1);
  }

  private static MeterListener _listen(IMeterFactory factory, List<(long, string?)> repairs, List<(long, string?)> gauge) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name.StartsWith("whizbang.stream_integrity.doubled_digest_bucket", StringComparison.Ordinal)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
      string? tag = null;
      foreach (var t in tags) {
        if (t.Key is "outcome" or "state") {
          tag = t.Value?.ToString();
        }
      }
      if (instrument.Name == "whizbang.stream_integrity.doubled_digest_bucket_repairs") {
        if (value != 0) {
          repairs.Add((value, tag));
        }
      } else {
        gauge.Add((value, tag));
      }
    });
    listener.Start();
    return listener;
  }

  private sealed class StepLogger : ILogger<DoubledDigestBucketRepairMaintenanceStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }
}
