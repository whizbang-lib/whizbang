// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3312: a group the removed-row walk set aside does not stay unverified. The walk visits every group once and is then
/// done, so nothing would reach the group again: once it is done, each lap over the groups still recorded as unchecked
/// tries each of them once. A try that runs out of time again leaves the group for the next lap, without a second warning
/// and without failing the step.
/// </summary>
/// <remarks>
/// A try is counted by a sequence, which keeps its count when the check that advanced it is rolled back.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/RemovedRowGiveBack.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  private const string COUNTED_TIMEOUT = "PERFORM nextval('tries_' || CASE p_type WHEN '" + TYPE_B + "' THEN 'b' ELSE 'c' END); " + RUNS_OUT_OF_TIME;

  [Test]
  public async Task AGroupSetAside_IsCheckedOnTheNextLap_OnceItsCheckFinishesInTimeAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    var deployed = await _groupCheckDefinitionAsync(conn);
    await _groupCheckAsync(conn, TYPE_B, RUNS_OUT_OF_TIME);
    var logger = new StepLogger();
    await _walkUntilDoneAsync(conn, logger, failures: 2);
    await Assert.That(await _shapesAsync(conn, origin)).Contains($"{TYPE_B}=unchecked").Because("precondition: the walk is done and left the group unchecked");
    await _executeAsync(conn, deployed);

    await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), logger)).IsNull();

    await Assert.That(await _shapesAsync(conn, origin)).Contains($"{TYPE_B}=unbalanced")
      .Because("the next cycle tries the group again with no operator step, and what the check finds replaces the unchecked finding");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(TYPE_B, StringComparison.Ordinal)
        && e.Message.Contains("unbalanced", StringComparison.Ordinal))).IsEqualTo(1).Because("the finding is news, so it is reported");
  }

  [Test]
  public async Task AGroupThatStaysTooSlow_IsTriedOncePerLap_WithoutAnotherWarning_OrAFailedStepAsync() {
    await using var conn = await _openAsync();
    var origin = await _threeGroupsToCheckAsync(conn);
    await _executeAsync(conn, "CREATE SEQUENCE tries_b; CREATE SEQUENCE tries_c");
    await _groupCheckAsync(conn, TYPE_B, COUNTED_TIMEOUT);
    await _groupCheckAsync(conn, TYPE_C, COUNTED_TIMEOUT);
    var logger = new StepLogger();
    await _walkUntilDoneAsync(conn, logger, failures: 3);
    var (triesB, triesC) = (await _triesAsync(conn, "b"), await _triesAsync(conn, "c"));
    var warnings = logger.Entries.Count(e => e.Level >= LogLevel.Warning);

    for (var lap = 1; lap <= 3; lap++) {
      await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), logger)).IsNull()
        .Because("a group known to be too slow, still too slow, is not a new failure");
      await Assert.That((await _triesAsync(conn, "b"), await _triesAsync(conn, "c"))).IsEqualTo((triesB + lap, triesC + lap))
        .Because("each lap tries each unchecked group once, and one that runs out of time does not hold back the next");
    }

    await Assert.That(logger.Entries.Count(e => e.Level >= LogLevel.Warning)).IsEqualTo(warnings)
      .Because("each group was reported when it was set aside; a lap that finds it still too slow does not warn again");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains(TYPE_B, StringComparison.Ordinal)
        && e.Message.Contains("still not checked", StringComparison.Ordinal))).IsEqualTo(3).Because("nothing is swallowed: each try that ran out is logged");
    await Assert.That(await _shapesAsync(conn, origin)).Contains($"{TYPE_B}=unchecked").And.Contains($"{TYPE_C}=unchecked");
  }

  [Test]
  public async Task ATryThatRunsOutOfTimeAgain_DoesNotSkipTheGiveBackAndTheRebuildAsync() {
    await using var conn = await _openAsync();
    var (decidable, undecidable) = await _groupsToGiveBackAndRebuildAsync(conn);
    var slow = (Guid)TrackedGuid.New();
    await _addUncheckedGroupsAsync(conn, slow, TYPE_B);
    await _groupCheckAsync(conn, TYPE_B, RUNS_OUT_OF_TIME);

    var failure = await _stepFailureAsync(new StreamIntegrityOptions { DoubledDigestBucketRepair = { GroupsPerCycle = 1000 } }, new StepLogger());

    await Assert.That(failure).IsNull();
    await Assert.That((await _removedRowAsync(conn, decidable, -1)).Count).IsEqualTo(0L);
    await Assert.That((await _removedRowAsync(conn, undecidable, -1)).Count).IsEqualTo(0L);
    await Assert.That(await _shapesAsync(conn, slow)).IsEquivalentTo(new[] { $"{TYPE_B}=unchecked" });
  }

  [Test]
  public async Task ATryThatFailsForAnotherReason_FailsTheStep_AfterTheRepairs_AndTheNextPassGoesOnBehindItAsync() {
    await using var conn = await _openAsync();
    var (decidable, _) = await _groupsToGiveBackAndRebuildAsync(conn);
    var origin = (Guid)TrackedGuid.New();
    await _addUncheckedGroupsAsync(conn, origin, TYPE_B, TYPE_C);
    await _groupCheckAsync(conn, TYPE_B, "RAISE EXCEPTION 'the check is broken';");
    var options = new StreamIntegrityOptions { DoubledDigestBucketRepair = { GroupsPerCycle = 1000 } };

    var failure = await _stepFailureAsync(options, new StepLogger());

    await Assert.That(failure?.Message ?? "").Contains("the check is broken").Because("only running out of time is expected of such a group");
    await Assert.That((await _removedRowAsync(conn, decidable, -1)).Count).IsEqualTo(0L);
    await Assert.That(await _stepFailureAsync(options, new StepLogger())).IsNull();
    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_B}=unchecked", $"{TYPE_C}=unbalanced" });
  }

  [Test]
  public async Task ALap_StopsAtTheTimeBound_AndTheNextPassGoesOnFromThereAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _addUncheckedGroupsAsync(conn, origin, TYPE_A, TYPE_B, TYPE_C);
    // Six seconds a reading against the default of ten: a pass reads the clock as it starts and after each group.
    var clock = new SteppingClock(TimeSpan.FromSeconds(6));

    await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), new StepLogger(), clock)).IsNull();
    await Assert.That(await _shapesAsync(conn, origin))
      .IsEquivalentTo(new[] { $"{TYPE_A}=unbalanced", $"{TYPE_B}=unbalanced", $"{TYPE_C}=unchecked" });

    await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), new StepLogger(), clock)).IsNull();
    await Assert.That(await _shapesAsync(conn, origin)).Contains($"{TYPE_C}=unbalanced");
  }

  [Test]
  public async Task ALapAnotherInstanceIsOn_IsLeftToItAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _addUncheckedGroupsAsync(conn, origin, TYPE_B);
    await _setAsync(conn, "removed_row_retry_cursor", "[]", "string");
    await using (var holder = await _openAsync()) {
      await using var tx = await holder.BeginTransactionAsync();
      await _executeAsync(holder, "SELECT 1 FROM wh_settings WHERE setting_key = 'removed_row_retry_cursor' FOR UPDATE");
      await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), new StepLogger())).IsNull();
    }
    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_B}=unchecked" })
      .Because("another instance takes the lap's groups, so none is tried twice in it");

    await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), new StepLogger())).IsNull();
    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_B}=unbalanced" });
  }

  [Test]
  public async Task AWalkStartedAgain_ThatSetsTheSameGroupAsideAgain_DoesNotReportItTwiceAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _addUncheckedGroupsAsync(conn, origin, TYPE_B);
    await _setAsync(conn, "removed_row_check_version", "0", "integer");
    await _setAsync(conn, "removed_row_check_cursor", "[]", "string");
    await _groupCheckAsync(conn, TYPE_B, RUNS_OUT_OF_TIME);
    var logger = new StepLogger();

    await Assert.That(await _stepFailureAsync(new StreamIntegrityOptions(), logger)).IsNotNull();

    await Assert.That(await _shapesAsync(conn, origin)).IsEquivalentTo(new[] { $"{TYPE_B}=unchecked" });
    await Assert.That(logger.Entries.Count(e => e.Message.Contains(TYPE_B, StringComparison.Ordinal) && e.Message.Contains("Removed rows not checked", StringComparison.Ordinal)))
      .IsEqualTo(0).Because("the group was reported when it was first set aside");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private static Task<string> _groupCheckDefinitionAsync(NpgsqlConnection conn) =>
    _textAsync(conn, "SELECT pg_get_functiondef('wh_check_removed_row_group(uuid, text, text, timestamptz)'::regprocedure)");

  /// <summary>Runs cycles until the walk is done, which takes <paramref name="failures"/> failed ones and at most one more.</summary>
  private async Task _walkUntilDoneAsync(NpgsqlConnection conn, StepLogger logger, int failures) {
    for (var cycle = 0; cycle <= failures; cycle++) {
      if (await _scalarAsync(conn, "SELECT setting_value::int FROM wh_settings WHERE setting_key = 'removed_row_check_version'") == 1) {
        return;
      }
      _ = await _stepFailureAsync(new StreamIntegrityOptions(), logger);
    }
    await Assert.That(await _scalarAsync(conn, "SELECT setting_value::int FROM wh_settings WHERE setting_key = 'removed_row_check_version'"))
      .IsEqualTo(1L).Because("precondition: the walk is done");
  }

  /// <summary>Groups a finished walk set aside and reported: each has one removed row and a finding of shape unchecked.</summary>
  private static async Task _addUncheckedGroupsAsync(NpgsqlConnection conn, Guid origin, params string[] types) {
    foreach (var type in types) {
      await _addRemovedRowNoPartExplainsAsync(conn, origin, type, epochs: 1);
      await _executeAsync(conn, """
        INSERT INTO wh_removed_row_findings
          (origin_service_id, scope_tenant, event_type, shape, events, streams, candidate_epochs, unrecorded, found_at, updated_at, reported)
        VALUES (@o, '', @t, 'unchecked', 0, 0, '{}', '{}', NOW(), NOW(), true)
        """, ("o", origin), ("t", type));
    }
    await _setAsync(conn, "removed_row_check_version", "1", "integer");
  }

  private static Task<long> _triesAsync(NpgsqlConnection conn, string group) =>
    _scalarAsync(conn, $"SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM tries_{group}");
}
