// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3312: a pass of the removed-row walk keeps the progress it made whatever a group costs. Each group is checked in a
/// statement of its own, which saves the walk's cursor with it; a pass starts no further group once it has run for its
/// time bound; a group whose check runs out of time as the first of a pass is set aside and reported, so it cannot hold
/// the walk; and a walk that fails still lets the give-back and the rebuild run before the step fails.
/// </summary>
/// <remarks>
/// Before, one statement checked every group the row budget allowed and saved the cursor at its end. On a store with few
/// removed rows and costly groups that was every group left, the statement ran into the command timeout, everything it had
/// done was rolled back, and the next cycle did the same. A group's timeout is played by its check raising the error a
/// canceled statement ends with (57014), so no test depends on how long a statement takes; the driver's own timeout is
/// proven once, against a check that waits for a lock the test holds.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/RemovedRowGiveBack.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DoubledDigestBucketRepairMaintenanceStep.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  private const string DURATION_KEY = "Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckMaxDuration";
  private const string TYPE_A = "Whizbang.Tests.WalkedA, Whizbang.Tests";
  private const string TYPE_B = "Whizbang.Tests.WalkedB, Whizbang.Tests";
  private const string TYPE_C = "Whizbang.Tests.WalkedC, Whizbang.Tests";
  private const string RUNS_OUT_OF_TIME = "RAISE EXCEPTION 'canceling statement due to statement timeout' USING ERRCODE = '57014';";

  [Test]
  public async Task AGroupThatRunsOutOfTime_LosesNoProgress_AndCannotHoldTheWalkInPlaceAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    await _groupCheckAsync(conn, TYPE_B, RUNS_OUT_OF_TIME);
    var logger = new StepLogger();

    var first = await _stepFailureAsync(new StreamIntegrityOptions(), logger);
    await Assert.That(await _walkCursorTypeAsync(conn)).IsEqualTo(TYPE_A)
      .Because("the group checked before the slow one keeps its progress, though the pass failed");
    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced" });
    await Assert.That(first).IsNotNull().Because("a pass whose walk failed is counted as a failed step");

    var second = await _stepFailureAsync(new StreamIntegrityOptions(), logger);
    await Assert.That(await _walkCursorTypeAsync(conn)).IsEqualTo(TYPE_B)
      .Because("the slow group had a pass's whole time to itself and still ran out, so the walk moves past it");
    await Assert.That(second).IsNotNull();
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(TYPE_B, StringComparison.Ordinal)
        && e.Message.Contains("not checked", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the group set aside is reported by name, once: nothing says its removed rows were checked");

    var third = await _stepFailureAsync(new StreamIntegrityOptions(), logger);
    await Assert.That(third).IsNull().Because("the groups after the slow one are checked as usual");
    await Assert.That(await _shapesAsync(conn, origin))
      .IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced", $"{TYPE_B}=unchecked", $"{TYPE_C}=unbalanced" });
    await Assert.That(await _scalarAsync(conn, "SELECT setting_value::int FROM wh_settings WHERE setting_key = 'removed_row_check_version'"))
      .IsEqualTo(1L).Because("the walk finishes");
    await Assert.That(logger.Entries.Count(e => e.Message.Contains(TYPE_B, StringComparison.Ordinal) && e.Message.Contains("not checked", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a group set aside is reported once, not every cycle");
  }

  [Test]
  public async Task APass_StartsNoFurtherGroup_OnceItHasRunForItsTimeBound_AndTheNextGoesOnFromThereAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    var options = _bound(new Dictionary<string, string?> { [DURATION_KEY] = "00:00:10" });
    // Each reading of the clock is six seconds after the last: a pass reads it as it starts and after each group.
    var clock = new SteppingClock(TimeSpan.FromSeconds(6));
    var checkedAfter = new List<int>();

    for (var pass = 0; pass < 2; pass++) {
      await Assert.That(await _stepFailureAsync(options, new StepLogger(), clock)).IsNull();
      checkedAfter.Add((await _shapesAsync(conn, origin)).Count);
    }

    await Assert.That(checkedAfter[0]).IsEqualTo(2)
      .Because("the pass ran 6 seconds after the first group and 12 after the second, past its ten, with the row budget barely touched");
    await Assert.That(checkedAfter[1]).IsEqualTo(3).Because("the next pass goes on from the cursor the last one saved");
  }

  [Test]
  public async Task AWalkThatFails_StillGivesBackAndRebuilds_AndThenFailsTheStepAsync() {
    await using var conn = await _openAsync();
    var (decidable, undecidable) = await _groupsToGiveBackAndRebuildAsync(conn);
    await _addRemovedRowNoPartExplainsAsync(conn, (Guid)TrackedGuid.New(), TYPE_A, epochs: 1);
    await _restartTheRemovedRowWalkAsync(conn);
    await _groupCheckAsync(conn, TYPE_A, "RAISE EXCEPTION 'the walk is broken';");
    var logger = new StepLogger();

    var failure = await _stepFailureAsync(new StreamIntegrityOptions { DoubledDigestBucketRepair = { GroupsPerCycle = 1000 } }, logger);

    await Assert.That((await _removedRowAsync(conn, decidable, -1)).Count).IsEqualTo(0L)
      .Because("the give-back repairs data and does not depend on the walk, so a failed walk does not skip it");
    await Assert.That((await _removedRowAsync(conn, undecidable, -1)).Count).IsEqualTo(0L)
      .Because("nor does it skip the rebuild from the archive");
    await Assert.That(failure?.Message ?? "").Contains("the walk is broken")
      .Because("the step still fails with the walk's own error, so the maintenance worker logs and counts it");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("walk failed", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the failure is logged as it happens, whatever the give-back does next");
  }

  [Test]
  public async Task AWalkThatLosesItsConnection_StillGivesBackAndRebuildsAsync() {
    await using var conn = await _openAsync();
    var (decidable, undecidable) = await _groupsToGiveBackAndRebuildAsync(conn);
    await _addRemovedRowNoPartExplainsAsync(conn, (Guid)TrackedGuid.New(), TYPE_A, epochs: 1);
    await _restartTheRemovedRowWalkAsync(conn);
    await _groupCheckAsync(conn, TYPE_A,
      "PERFORM pg_terminate_backend(a.pid) FROM pg_stat_activity a WHERE a.pid = pg_backend_pid() AND a.datname = current_database();");

    var failure = await _stepFailureAsync(
      new StreamIntegrityOptions { DoubledDigestBucketRepair = { GroupsPerCycle = 1000 } }, new StepLogger());

    await Assert.That((await _removedRowAsync(conn, decidable, -1)).Count).IsEqualTo(0L)
      .Because("the connection the walk lost is opened again for the give-back");
    await Assert.That((await _removedRowAsync(conn, undecidable, -1)).Count).IsEqualTo(0L);
    await Assert.That(failure).IsNotNull();
  }

  [Test]
  public async Task AGroupThatOutrunsTheCommandTimeout_IsSetAsideAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    // The first group's check waits for a lock this test holds, so it can only end at the walk's command timeout.
    await _groupCheckAsync(conn, TYPE_A, "PERFORM pg_advisory_xact_lock(3312);");
    await using var holder = await _openAsync();
    await _executeAsync(holder, "SELECT pg_advisory_lock(3312)");
    await using var walker = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 2 }.ConnectionString);
    await walker.OpenAsync();

    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(walker, "\"public\"", groups: 4, logger: null, metrics: null, CancellationToken.None))
      .Throws<NpgsqlException>().Because("a walk that failed fails its cycle");

    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_A}=unchecked" })
      .Because("the group had the pass to itself and did not finish within the command timeout");
    await Assert.That(await _walkCursorTypeAsync(conn)).IsEqualTo(TYPE_A).Because("the next pass goes on behind it");
  }

  [Test]
  public async Task AWalkCanceledInAGroup_StopsTheCycleAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    using var shutdown = new CancellationTokenSource();
    // The clock is read after the first group, so the cancellation meets the statement of the second.
    var clock = new SteppingClock(TimeSpan.FromSeconds(1), reading => {
      if (reading == 2) {
        shutdown.Cancel();
      }
    });

    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(
        conn, "\"public\"", new DoubledDigestBucketRepairOptions(), clock, null, null, shutdown.Token))
      .Throws<OperationCanceledException>().Because("a shutdown is not a failure of the walk: nothing after it runs");

    await using var after = await _openAsync();
    await Assert.That(await _shapesAsync(after, origin)).IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced" })
      .Because("the group checked before the shutdown is saved");
  }

  [Test]
  public async Task AnotherInstanceTakingTheWalkBetweenTwoGroups_EndsThePass_WhichReportsWhatItCheckedAsync() {
    await using var conn = await _openAsync();
    _ = await _threeGroupsToCheckAsync(conn);
    await using var holder = await _openAsync();
    await using var tx = await holder.BeginTransactionAsync();
    var clock = new SteppingClock(TimeSpan.FromSeconds(1), reading => {
      if (reading == 2) {
        using var take = holder.CreateCommand();
        take.CommandText = "SELECT 1 FROM wh_settings WHERE setting_key = 'removed_row_check_cursor' FOR UPDATE";
        _ = take.ExecuteScalar();
      }
    });

    var cycle = await RemovedRowGiveBack.RunAsync(conn, "\"public\"", new DoubledDigestBucketRepairOptions(), clock, null, null, CancellationToken.None);

    await Assert.That((cycle.Checked, cycle.Found, cycle.RowsChecked, cycle.GroupsLeft)).IsEqualTo((1, 1, 1L, (long?)2L));
  }

  [Test]
  public async Task AGroupIsSetAside_OnlyWhileTheWalkStandsWhereTheCallerSawItAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    var seen = await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'removed_row_check_cursor'");
    const string SET_ASIDE = "SELECT count(*) FROM wh_set_aside_removed_row_group(@c, NOW())";
    _ = await _scalarAsync(conn, "SELECT visited FROM wh_check_next_removed_row_group(NOW())");

    await Assert.That(await _scalarAsync(conn, SET_ASIDE, ("c", seen))).IsEqualTo(0L)
      .Because("another instance walked past the group, so the one now after the cursor is not the one that ran out of time");
    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced" });

    for (var group = 0; group < 2; group++) {
      seen = await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'removed_row_check_cursor'");
      await Assert.That(await _scalarAsync(conn, SET_ASIDE, ("c", seen))).IsEqualTo(1L);
    }
    await Assert.That(await _shapesAsync(conn, origin))
      .IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced", $"{TYPE_B}=unchecked", $"{TYPE_C}=unchecked" });
    await Assert.That(await _scalarAsync(conn, "SELECT wh_removed_row_groups_left()")).IsEqualTo(0L);
    seen = await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'removed_row_check_cursor'");
    await Assert.That(await _scalarAsync(conn, SET_ASIDE, ("c", seen))).IsEqualTo(0L).Because("a walk that is done has no group to set aside");

    _ = await _scalarAsync(conn, "SELECT count(*) FROM wh_check_removed_row_group(@o, '', @t, NOW())", ("o", origin), ("t", TYPE_B));
    await Assert.That(await _shapesAsync(conn, origin)).Contains($"{TYPE_B}=unbalanced")
      .Because("a later check of the group replaces the finding that said it was not checked");
  }

  [Test]
  public async Task TheWalk_StartsAgain_WhenItsCursorRowIsGoneAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    await _executeAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'removed_row_check_cursor'");

    await Assert.That(await _scalarAsync(conn, "SELECT wh_removed_row_groups_left()")).IsEqualTo(3L);
    var cycle = await RemovedRowGiveBack.RunAsync(conn, "\"public\"", groups: 4, logger: null, metrics: null, CancellationToken.None);

    await Assert.That((cycle.Checked, cycle.GroupsLeft)).IsEqualTo((3, (long?)0L));
    await Assert.That((await _shapesAsync(conn, origin)).Count).IsEqualTo(3);
  }

  [Test]
  public async Task AStoreWithNothingRemoved_FinishesTheWalkAtOnceAsync() {
    await using var conn = await _openAsync();
    await _restartTheRemovedRowWalkAsync(conn);

    var cycle = await RemovedRowGiveBack.RunAsync(conn, "\"public\"", groups: 4, logger: null, metrics: null, CancellationToken.None);

    await Assert.That((cycle.Checked, cycle.GroupsLeft)).IsEqualTo((0, (long?)0L));
    await Assert.That(await _scalarAsync(conn, "SELECT setting_value::int FROM wh_settings WHERE setting_key = 'removed_row_check_version'"))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task ThePreviousReleasesCall_KeepsTheWalksMeaningAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);

    await Assert.That(await _walkAsync(conn, budget: 2)).IsEqualTo((2, 2, 2L, 1L))
      .Because("an instance of the previous release passes a budget of rows and reads the four columns it knows");
    await using (var holder = await _openAsync()) {
      await using var tx = await holder.BeginTransactionAsync();
      await _executeAsync(holder, "SELECT 1 FROM wh_settings WHERE setting_key = 'removed_row_check_cursor' FOR UPDATE");
      await Assert.That(await _textAsync(conn, "SELECT (visited, found, rows_checked, groups_left)::text FROM wh_check_removed_row_groups(2, NOW())"))
        .IsEqualTo("(-1,0,0,)").Because("the walk is another instance's, and what is left is not known");
    }
    await Assert.That(await _walkAsync(conn, budget: 2)).IsEqualTo((1, 1, 1L, 0L));
    await Assert.That((await _shapesAsync(conn, origin)).Count).IsEqualTo(3);
  }

  // ── helpers ──────────────────────────────────────────────────────────

  /// <summary>Three groups of one origin, in the walk's order, each with one removed row; the walk stands before them.</summary>
  private static async Task<Guid> _threeGroupsToCheckAsync(NpgsqlConnection conn) {
    var origin = (Guid)TrackedGuid.New();
    foreach (var type in new[] { TYPE_A, TYPE_B, TYPE_C }) {
      await _addRemovedRowNoPartExplainsAsync(conn, origin, type, epochs: 1);
    }
    await _restartTheRemovedRowWalkAsync(conn);
    return origin;
  }

  /// <summary>
  /// A group the give-back decides (its restored events' removal sits at -1) and one it cannot, which the archive rebuilds
  /// (an archived event cut with its position shares the epoch the restored event's position names).
  /// </summary>
  private static async Task<(Guid Decidable, Guid Undecidable)> _groupsToGiveBackAndRebuildAsync(NpgsqlConnection conn) {
    var (decidable, undecidable) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var restoredA = (Guid)TrackedGuid.New();
    var ghostsA = await _receiveUnpositionedAsync(conn, decidable, restoredA, 2);
    await _archiveAsync(conn, restoredA, null);
    var (restoredB, positionedB) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var ghostB = await _receiveUnpositionedAsync(conn, undecidable, restoredB, 1);
    _ = await _receiveAsync(conn, undecidable, positionedB, 1);
    await _archiveAsync(conn, restoredB, null);
    await _archiveAsync(conn, positionedB, null);
    await _rollOffAsync(conn, restoredA, restoredB, positionedB);
    await _restoreUnderTheLegacyUncarryAsync(conn, restoredA);
    await _restoreUnderTheLegacyUncarryAsync(conn, restoredB);
    await _positionAsync(conn, ghostsA, [3, 4]);
    await _positionAsync(conn, ghostB, [5]);
    await _upgradeAsync(conn);
    return (decidable, undecidable);
  }

  /// <summary>The deployed check of one group, with <paramref name="statement"/> run first when it checks <paramref name="type"/>.</summary>
  private static async Task _groupCheckAsync(NpgsqlConnection conn, string type, string statement) {
    var definition = await _textAsync(conn,
      "SELECT pg_get_functiondef('wh_check_removed_row_group(uuid, text, text, timestamptz)'::regprocedure)");
    const string BODY = "BEGIN\n";
    if (!definition.Contains(BODY, StringComparison.Ordinal)) {
      throw new InvalidOperationException("the setup did not find the body of wh_check_removed_row_group");
    }
    var at = definition.IndexOf(BODY, StringComparison.Ordinal) + BODY.Length;
    await _executeAsync(conn, definition.Insert(at, $"  IF p_type = '{type}' THEN {statement} END IF;\n"));
  }

  /// <summary>One cycle of the step: null when it succeeded, else what it threw.</summary>
  private async Task<Exception?> _stepFailureAsync(StreamIntegrityOptions options, StepLogger logger, TimeProvider? clock = null) {
    await using var context = CreateDbContext();
    var services = new ServiceCollection().AddSingleton(context).AddSingleton(Options.Create(options));
    if (clock is not null) {
      services.AddSingleton(clock);
    }
    await using var provider = services.BuildServiceProvider();
    try {
      await new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger).RunAsync(provider, CancellationToken.None);
      return null;
    } catch (NpgsqlException failure) {
      return failure;
    }
  }

  private static Task<string> _walkCursorTypeAsync(NpgsqlConnection conn) =>
    _textAsync(conn, "SELECT setting_value::jsonb ->> 2 FROM wh_settings WHERE setting_key = 'removed_row_check_cursor'");

  private static async Task<List<string>> _shapesAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type || '=' || shape FROM wh_removed_row_findings WHERE origin_service_id = @o ORDER BY event_type";
    cmd.Parameters.AddWithValue("o", origin);
    var shapes = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      shapes.Add(reader.GetString(0));
    }
    return shapes;
  }

  /// <summary>A clock each reading of which is a fixed step after the last; <paramref name="onReading"/> sees each reading's number.</summary>
  private sealed class SteppingClock(TimeSpan step, Action<int>? onReading = null) : TimeProvider {
    private int _readings;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() {
      var reading = Interlocked.Increment(ref _readings);
      onReading?.Invoke(reading);
      return reading * step.Ticks;
    }
  }
}
