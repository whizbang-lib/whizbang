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
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3237: the walk that checks every group once for a removed count with no event behind it
/// (<c>wh_check_removed_row_groups</c>) is paced by the work it does, not by a small fixed number of groups. It visits only
/// the groups a removed row or a recorded event names, since a group with neither has no removed count to explain, and each
/// pass checks groups until the removed rows and recorded events it read reach the configured budget
/// (<c>DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle</c>). Each pass logs how far it got and gauges the groups left.
/// </summary>
/// <remarks>
/// Before migration 1621 the walk took the groups of every digest bucket, in (lane, tenant, type) order, four per pass: on a
/// store with many groups on its local lane, which sorts first, a received group's finding waited behind all of them.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/RemovedRowGiveBack.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DoubledDigestBucketRepairMaintenanceStep.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  private const string GROUPS_LEFT = "whizbang.stream_integrity.removed_row_check_groups_left";
  private const string ROWS_KEY = "Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle";

  [Test]
  public async Task ManyLocalGroupsWithNothingRemoved_DoNotHoldBackAReceivedGroupsFinding_PastOnePassAsync() {
    await using var conn = await _openAsync();
    await _addLocalGroupsWithNothingRemovedAsync(conn, 200);
    var received = (Guid)TrackedGuid.New();
    await _addRemovedRowNoPartExplainsAsync(conn, received, TYPE, epochs: 1);
    await _restartTheRemovedRowWalkAsync(conn);
    var logger = new StepLogger();

    await _runStepAsync(new StreamIntegrityOptions(), logger, metrics: null);

    await Assert.That(await _findingShapeAsync(conn, received)).IsEqualTo("unbalanced")
      .Because("the received group is the only one with a removed row, so the walk reaches it on its first pass");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(received.ToString(), StringComparison.Ordinal)))
      .IsEqualTo(1).Because("and reports it");
  }

  [Test]
  public async Task ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync() {
    await using var conn = await _openAsync();
    await _addLocalGroupsWithNothingRemovedAsync(conn, 200);
    var origin = (Guid)TrackedGuid.New();
    for (var i = 0; i < 30; i++) {
      await _addRemovedRowNoPartExplainsAsync(conn, origin, $"Whizbang.Tests.PacedType{i:D2}, Whizbang.Tests", epochs: 1);
    }
    await _restartTheRemovedRowWalkAsync(conn);
    var options = _bound(new Dictionary<string, string?> { [ROWS_KEY] = "10" });
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var left = new List<long>();
    using var listener = _listenGroupsLeft(factory, left);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    var logger = new StepLogger();
    var found = new List<long>();
    var done = new List<long>();

    for (var pass = 0; pass < 3; pass++) {
      await _runStepAsync(options, logger, metrics);
      listener.RecordObservableInstruments();
      found.Add(await _scalarAsync(conn, "SELECT count(*) FROM wh_removed_row_findings WHERE origin_service_id = @o", ("o", origin)));
      done.Add(await _scalarAsync(conn, "SELECT COALESCE((SELECT setting_value::int FROM wh_settings WHERE setting_key = 'removed_row_check_version'), 0)"));
    }

    await Assert.That(found).IsEquivalentTo(new long[] { 10, 20, 30 })
      .Because("each pass checks the groups whose removed rows fill its budget of ten, and none of the 200 groups with none");
    await Assert.That(done).IsEquivalentTo(new long[] { 0, 0, 1 }).Because("the third pass reaches the last group, so the walk is done");
    await Assert.That(left).IsEquivalentTo(new long[] { 20, 10, 0 }).Because("the gauge shows the groups the walk has still to check");
    var progress = logger.Entries.Where(e => e.Level == LogLevel.Information && e.Message.StartsWith("Removed-row audit", StringComparison.Ordinal))
      .Select(e => e.Message).ToList();
    await Assert.That(progress.Count).IsEqualTo(3).Because("each pass that checks a group logs its progress");
    await Assert.That(progress[0]).Contains("10 group(s) checked").And.Contains("20 group(s) left");
    await Assert.That(progress[2]).Contains("0 group(s) left");

    await _runStepAsync(options, logger, metrics);

    await Assert.That(logger.Entries.Count(e => e.Message.StartsWith("Removed-row audit", StringComparison.Ordinal))).IsEqualTo(3)
      .Because("a walk that is done checks nothing and logs nothing more");
  }

  [Test]
  public async Task AGroupLargerThanTheBudget_IsCheckedWholeInOnePass_AndTheNextPassTakesTheNextAsync() {
    await using var conn = await _openAsync();
    var (first, second) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    // Postgres orders uuids by their bytes, as their text sorts; Guid.CompareTo orders its fields differently.
    var (low, high) = string.CompareOrdinal(first.ToString(), second.ToString()) < 0 ? (first, second) : (second, first);
    await _addRemovedRowNoPartExplainsAsync(conn, low, TYPE, epochs: 5);
    await _addRemovedRowNoPartExplainsAsync(conn, high, TYPE, epochs: 1);
    await _restartTheRemovedRowWalkAsync(conn);

    var passOne = await _walkAsync(conn, budget: 2);
    var passTwo = await _walkAsync(conn, budget: 2);

    await Assert.That(passOne).IsEqualTo((1, 1, 5L, 1L))
      .Because("a group is checked whole however many rows it has, so a pass always moves, then stops at its budget");
    await Assert.That(passTwo).IsEqualTo((1, 1, 1L, 0L)).Because("the next pass takes the next group, and the walk is done");
    await Assert.That(await _walkAsync(conn, budget: 2)).IsEqualTo((0, 0, 0L, 0L)).Because("a walk that is done checks nothing");
  }

  [Test]
  public async Task AGroupKnownOnlyByItsRecordedEvents_IsCheckedAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_unreturned_removed_events (origin_service_id, scope_tenant, event_type, digest_id, event_id, stream_id, recorded_at)
      VALUES (@o, '', @t, @d, @d, @d, NOW())
      """, ("o", origin), ("t", TYPE), ("d", (Guid)TrackedGuid.New()));
    await _restartTheRemovedRowWalkAsync(conn);

    var pass = await _walkAsync(conn, budget: 100);

    await Assert.That(pass).IsEqualTo((1, 1, 1L, 0L)).Because("a recorded event with no removed row behind it is a removed count to explain");
    await Assert.That(await _findingShapeAsync(conn, origin)).IsEqualTo("unbalanced");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private async Task _runStepAsync(StreamIntegrityOptions options, StepLogger logger, StreamIntegrityMetrics? metrics) {
    await using var context = CreateDbContext();
    var services = new ServiceCollection().AddSingleton(context).AddSingleton(Options.Create(options));
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    await using var provider = services.BuildServiceProvider();
    var step = new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger);
    await step.RunAsync(provider, CancellationToken.None);
  }

  /// <summary>Integrity options bound from configuration, as a host binds them.</summary>
  private static StreamIntegrityOptions _bound(Dictionary<string, string?> values) {
    var options = new StreamIntegrityOptions();
    new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Whizbang:StreamIntegrity").Bind(options);
    return options;
  }

  /// <summary>Groups of the local lane, one bucket each, that never carried: nothing was ever removed from them.</summary>
  private static Task _addLocalGroupsWithNothingRemovedAsync(NpgsqlConnection conn, int count) =>
    _executeAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      SELECT '00000000-0000-0000-0000-000000000000', '', 'Whizbang.Tests.LocalType' || lpad(g::text, 4, '0') || ', Whizbang.Tests',
             gen_random_uuid(), g, g, 1
      FROM generate_series(1, @n) g
      """, ("n", count));

  /// <summary>A group's removed rows, one per epoch, that no carried part stands behind: an unbalanced finding.</summary>
  private static Task _addRemovedRowNoPartExplainsAsync(NpgsqlConnection conn, Guid origin, string type, int epochs) =>
    _executeAsync(conn, """
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      SELECT @o, '', @t, e, 11, 13, 1, NOW() FROM generate_series(0, @n - 1) e
      """, ("o", origin), ("t", type), ("n", epochs));

  /// <summary>The walk as an upgrade starts it: not done, at the start.</summary>
  private static async Task _restartTheRemovedRowWalkAsync(NpgsqlConnection conn) {
    await _setAsync(conn, "removed_row_check_version", "0", "integer");
    await _setAsync(conn, "removed_row_check_cursor", "[]", "string");
    await _executeAsync(conn, "DELETE FROM wh_removed_row_findings");
  }

  private static async Task<(int Visited, int Found, long Rows, long Left)> _walkAsync(NpgsqlConnection conn, int budget) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT visited, found, rows_checked, groups_left FROM wh_check_removed_row_groups(@b, NOW())";
    cmd.Parameters.AddWithValue("b", budget);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3));
  }

  private static async Task<string?> _findingShapeAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT shape FROM wh_removed_row_findings WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("o", origin);
    return await cmd.ExecuteScalarAsync() as string;
  }

  private static MeterListener _listenGroupsLeft(IMeterFactory factory, List<long> left) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == GROUPS_LEFT) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => left.Add(value));
    listener.Start();
    return listener;
  }
}
