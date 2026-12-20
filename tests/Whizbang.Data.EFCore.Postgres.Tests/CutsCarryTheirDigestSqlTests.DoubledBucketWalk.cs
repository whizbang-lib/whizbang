// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3223: the walk that finds the buckets a restore before 1255 counted twice visited every stream of the store, two
/// thousand per maintenance pass. On a store of a million and a half streams a pass every quarter of an hour needs weeks,
/// and the doubled buckets it had not reached kept their events counted twice in the consumer's sealed epochs, so the
/// consumer read a window as holding more than its origin and its seal never moved. A doubled bucket is always a rolled-off
/// one (its cut's carried detail cleared), and few buckets are: once the framework has built the index of rolled-off
/// buckets, the walk visits those alone, so it reaches every doubled bucket in a number of passes set by how many buckets
/// rolled off, not by the size of the store. Until the index is built it walks every stream, as before.
/// </summary>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
public partial class CutsCarryTheirDigestSqlTests {
  private const string ROLLED_OFF_INDEX = "idx_stream_digests_rolled_off";
  private const int ORDINARY_STREAMS = 12;

  [Test]
  public async Task TheDetection_VisitsOnlyRolledOffBuckets_SoADoubledBucketPastAnyNumberOfOrdinaryStreamsIsReachedAsync() {
    await using var conn = await _openAsync();
    var (ordinary, resting, doubled) = _streamsInWalkOrder();
    foreach (var stream in ordinary) {
      await _emitAsync(conn, stream, 2);
    }
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, resting, doubled);
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await _restartTheWalkAsync(conn);
    await _buildTheRolledOffIndexAsync(conn);

    var walked = await _walkOneAtATimeAsync(conn);

    await Assert.That(walked).IsEquivalentTo(new long[] { 1, 1, 0 })
      .Because($"the walk visits the two rolled-off buckets alone, not the {ORDINARY_STREAMS} ordinary streams before them");
    await Assert.That(await _marksAsync(conn)).IsEquivalentTo([doubled])
      .Because("the doubled bucket is reached and marked; the stream still archived is rolled off but not wholly live");
    await Assert.That(await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'doubled_digest_scan_version'"))
      .IsEqualTo("1").Because("the walk is recorded as done once no rolled-off bucket is left past its cursor");
  }

  [Test]
  public async Task TheDetection_BeforeTheIndexIsBuilt_WalksEveryStreamAsBeforeAsync() {
    await using var conn = await _openAsync();
    var (ordinary, resting, doubled) = _streamsInWalkOrder();
    foreach (var stream in ordinary) {
      await _emitAsync(conn, stream, 2);
    }
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, resting, doubled);
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await _restartTheWalkAsync(conn);

    var walked = await _walkOneAtATimeAsync(conn);

    await Assert.That(walked.Count(v => v == 1)).IsEqualTo(ORDINARY_STREAMS + 2)
      .Because("without the index the walk reads every stream in turn: a read of the rolled-off buckets alone would scan the store");
    await Assert.That(await _marksAsync(conn)).IsEquivalentTo([doubled]);
  }

  [Test]
  public async Task TheCounts_SayHowManyRolledOffBucketsTheWalkHasLeft_OnceTheIndexIsBuiltAsync() {
    await using var conn = await _openAsync();
    var (ordinary, resting, doubled) = _streamsInWalkOrder();
    await _emitAsync(conn, ordinary[0], 2);
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, resting, doubled);
    await _restartTheWalkAsync(conn);

    await Assert.That(await _unwalkedAsync(conn)).IsNull()
      .Because("without the index the count would read the whole store, so it is not taken");

    await _buildTheRolledOffIndexAsync(conn);
    await Assert.That(await _unwalkedAsync(conn)).IsEqualTo(2L).Because("both rolled-off buckets lie past the cursor");
    _ = await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)");
    await Assert.That(await _unwalkedAsync(conn)).IsEqualTo(1L);
    _ = await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)");
    _ = await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)");
    await Assert.That(await _unwalkedAsync(conn)).IsEqualTo(0L).Because("a walk that is done has nothing left");
  }

  [Test]
  public async Task TheStep_ReportsHowFarTheWalkHasGot_AndGaugesWhatIsLeft_UntilItReachesTheDoubledBucketAsync() {
    await using var conn = await _openAsync();
    var (ordinary, resting, doubled) = _streamsInWalkOrder();
    foreach (var stream in ordinary) {
      await _emitAsync(conn, stream, 2);
    }
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    var before = await _bucketAsync(conn, doubled);
    await _archiveAndRollOffAsync(conn, resting, doubled);
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await _restartTheWalkAsync(conn);
    await _buildTheRolledOffIndexAsync(conn);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var repairs = new List<(long Value, string? Outcome)>();
    var gauge = new List<(long Value, string? State)>();
    using var listener = _listen(factory, repairs, gauge);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var context = CreateDbContext();
    await using var provider = new ServiceCollection().AddSingleton(context).AddSingleton(metrics)
      .AddSingleton(Options.Create(new StreamIntegrityOptions { DoubledDigestBucketRepair = { ScanStreamsPerCycle = 1 } }))
      .BuildServiceProvider();
    var logger = new StepLogger();
    var step = new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger);

    await step.RunAsync(provider, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(gauge).Contains((1L, "unwalked"))
      .Because($"one rolled-off bucket is left to visit, whatever the {ORDINARY_STREAMS} ordinary streams before it");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains("visited 1", StringComparison.Ordinal) && e.Message.Contains("1 rolled-off bucket(s) left", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("each cycle of the walk says how far it has got");

    gauge.Clear();
    await step.RunAsync(provider, CancellationToken.None);
    listener.RecordObservableInstruments();

    var bucket = await _bucketAsync(conn, doubled);
    await Assert.That((bucket.Lo, bucket.Hi, bucket.Count)).IsEqualTo((before.Lo, before.Hi, before.Count))
      .Because("the second cycle reaches the doubled bucket, marks it and repairs it");
    await Assert.That(repairs).Contains((1L, "repaired"));
    await Assert.That(gauge).Contains((0L, "unwalked")).Because("nothing is left to visit");
  }

  [Test]
  public async Task TheStep_BeforeTheIndexIsBuilt_SaysItReadsEveryStream_AndPublishesNoUnwalkedReadingAsync() {
    await using var conn = await _openAsync();
    var (ordinary, resting, doubled) = _streamsInWalkOrder();
    await _emitAsync(conn, ordinary[0], 2);
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, doubled, 2);
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, resting, doubled);
    await _restartTheWalkAsync(conn);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var repairs = new List<(long Value, string? Outcome)>();
    var gauge = new List<(long Value, string? State)>();
    using var listener = _listen(factory, repairs, gauge);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var context = CreateDbContext();
    await using var provider = new ServiceCollection().AddSingleton(context).AddSingleton(metrics)
      .AddSingleton(Options.Create(new StreamIntegrityOptions { DoubledDigestBucketRepair = { ScanStreamsPerCycle = 1 } }))
      .BuildServiceProvider();
    var logger = new StepLogger();

    await new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger).RunAsync(provider, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains("visited 1", StringComparison.Ordinal)
        && e.Message.Contains("reads every stream", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("a pass before the index is built says so, since what it has left cannot be counted cheaply");
    await Assert.That(gauge.Any(g => g.State == "unwalked")).IsFalse()
      .Because("what the walk has left is not known, so no reading is published");
  }

  // ===== helpers =====

  /// <summary>
  /// Stream ids in the walk's order (the database's uuid order): the ordinary streams first, then a stream that stays
  /// archived, then the one a legacy restore doubles, so a walk of every stream reaches the doubled one last.
  /// </summary>
  private static (Guid[] Ordinary, Guid Resting, Guid Doubled) _streamsInWalkOrder() {
    var ids = Enumerable.Range(0, ORDINARY_STREAMS + 2).Select(_ => (Guid)TrackedGuid.New())
      .OrderBy(g => g.ToString("N"), StringComparer.Ordinal).ToArray();
    return (ids[..ORDINARY_STREAMS], ids[ORDINARY_STREAMS], ids[ORDINARY_STREAMS + 1]);
  }

  /// <summary>The walk left unfinished at the start of the store, as on a store too large to walk inside the upgrade.</summary>
  private static async Task _restartTheWalkAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'doubled_digest_scan_version'");
    await _executeAsync(conn, $"UPDATE wh_settings SET setting_value = '{ZERO}' WHERE setting_key = 'doubled_digest_scan_cursor'");
    await _executeAsync(conn, "DELETE FROM wh_doubled_digest_buckets");
  }

  /// <summary>The framework's index of rolled-off buckets, built as the index maintenance step builds it after the migrations.</summary>
  private static async Task _buildTheRolledOffIndexAsync(NpgsqlConnection conn) {
    var index = ConcurrentIndexBuild.FrameworkIndexes.SingleOrDefault(i => i.Name == ROLLED_OFF_INDEX);
    if (index is not null) {
      _ = await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 120);
    }
  }

  private static async Task<List<long>> _walkOneAtATimeAsync(NpgsqlConnection conn) {
    var walked = new List<long>();
    for (var call = 0; call < ORDINARY_STREAMS + 5; call++) {
      var visited = await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)");
      walked.Add(visited);
      if (visited == 0) {
        break;
      }
    }
    return walked;
  }

  private static async Task<long?> _unwalkedAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT unwalked FROM wh_doubled_digest_bucket_counts()";
    var value = await cmd.ExecuteScalarAsync();
    return value is DBNull or null ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
  }
}
