// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3281: the first answer at the level that sets a legacy twin aside, from an origin recorded at an earlier level, asks
/// every child of a twinned composite again (#3264). The answer did that itself, in its own transaction, one twin probe per
/// unknown row the consumer held for the origin; with thousands of them the answer ran past its command timeout and rolled
/// back, the level with it, so the next answer paid the same scan and every answer from that origin was dropped. The
/// answer now records the level and that the re-ask is due, and the position fill's cycle asks the children again in
/// bounded batches, each its own statement, resuming from the origin's cursor.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1600_ATwinsCompositeIsAskedAgainInBoundedBatches.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  /// <summary>The most composites the modeled command timeout lets one transaction probe.</summary>
  private const int PROBES_PER_TRANSACTION = 4;

  [Test]
  public async Task AFirstAnswerAtTheTwinLevel_FromAnOriginWithMoreUnknownsThanATimeoutAllows_IsApplied_AndTheReaskFinishesInBoundedBatchesAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> waiting = [];
    for (var composite = 0; composite < 3; composite++) {
      var twinned = await _twinnedCompositeAsync(conn, origin, _legacyAt.AddMinutes(composite));
      waiting.AddRange([twinned.First, twinned.Duplicate, twinned.Last]);
    }
    // The origin answered at level 1; then each child was answered unknown by its earlier release and waits its recheck:
    // none is due.
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 1)", origin, _now);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, unable_answers)
      SELECT unnest($1::uuid[]), $2, $3, 0, 1
      """, waiting.ToArray(), origin, _now);
    var firstHeld = await _storeAsync(conn, Guid.CreateVersion7(_currentAt), origin, TrackedGuid.New().Value, 1, null, TENANT, OTHER_TYPE);
    var secondHeld = await _storeAsync(conn, Guid.CreateVersion7(_currentAt.AddMinutes(1)), origin, TrackedGuid.New().Value, 1, null,
      TENANT, OTHER_TYPE);
    await _parkAsync(conn, origin);
    await _executeAsync(conn, TwinScanTimeout.Install(PROBES_PER_TRANSACTION));
    var store = new OriginPositionStore(_connection());

    var first = await store.FillAsync(_twinLevelAnswer(origin, firstHeld, 9_001), _now, CancellationToken.None);
    var level = await _levelAsync(conn, origin);
    var dueAfterTheAnswer = await _dueAsync(conn);
    var second = await store.FillAsync(_twinLevelAnswer(origin, secondHeld, 9_002), _now, CancellationToken.None);
    List<int> dueAfterEachCycle = [];
    List<int> reportedByEachCycle = [];
    List<Guid> woke = [];
    await using var services = _fillServices(maxRowsReadPerBatch: PROBES_PER_TRANSACTION, maxBatchesPerCycle: 1);
    for (var cycle = 0; cycle < 4; cycle++) {
      var filled = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);
      reportedByEachCycle.Add(filled.TwinnedChildrenAskedAgain);
      dueAfterEachCycle.Add((await _dueAsync(conn)).Count);
      if (cycle == 0) {
        woke = await _listAsync(conn, "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL AND parked_count IS NULL");
      }
    }
    await _executeAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = $1", _now);
    _ = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);
    var dueOnceThePassEnded = await _dueAsync(conn);

    await Assert.That(first.Filled).IsEqualTo(1)
      .Because($"the first answer at the twin level is applied though the consumer holds {waiting.Count} unknown rows for its origin, "
               + $"more than one statement probes within its timeout ({PROBES_PER_TRANSACTION})");
    await Assert.That(level).IsEqualTo(IntegrityCapability.SETS_ASIDE_LEGACY_TWINS).Because("and its level is recorded with it");
    await Assert.That(dueAfterTheAnswer).IsEmpty()
      .Because("the answer reads none of the origin's unknown rows: its cost does not grow with how many the consumer holds");
    await Assert.That(second.Filled).IsEqualTo(1).Because("and every later answer from the origin is applied");
    await Assert.That(dueAfterEachCycle).IsEquivalentTo([4, 8, 9, 9], CollectionOrdering.Matching)
      .Because("the fill's cycles ask the twinned composites' children again, at most a batch's rows a statement, from where the "
               + "last batch stopped, until every one is asked");
    await Assert.That(reportedByEachCycle).IsEquivalentTo([4, 4, 1, 0], CollectionOrdering.Matching)
      .Because("each cycle reports the children it made due; it needs no wire, being this service's own bookkeeping");
    await Assert.That(woke).IsEquivalentTo([origin]).Because("the origin's walk parked over them wakes to ask them");
    await Assert.That(dueOnceThePassEnded).IsEmpty().Because("once: the pass ended and is not run again");
  }

  [Test]
  public async Task TheTwinReask_ReadsAtMostItsBatchOfTheOriginsRows_FromItsCursor_AndEndsOnceAsync() {
    await using var conn = await _openAsync();
    var (origin, other, fresh) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var twinned = await _twinnedCompositeAsync(conn, origin);
    var lone = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    var otherTwinned = await _twinnedCompositeAsync(conn, other, _legacyAt.AddMinutes(2));
    var freshTwinned = await _twinnedCompositeAsync(conn, fresh, _legacyAt.AddMinutes(3));
    Guid[] held = [twinned.First, twinned.Duplicate, twinned.Last, lone, otherTwinned.First, otherTwinned.Last, freshTwinned.Last];
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT es.event_id, es.origin_service_id, $2, 1 FROM wh_event_store es WHERE es.event_id = ANY($1)
      """, held, _now);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 1)", origin, _now);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 1)", other, _now);
    await _parkAsync(conn, origin);

    var beforeAnyTwinLevelAnswer = await _twinReaskAsync(conn, 2);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", origin, _now);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", origin, _now);
    var dueOnTheAnswers = await _dueAsync(conn);
    List<string> batches = [];
    for (var batch = 0; batch < 3; batch++) {
      batches.AddRange(await _twinReaskAsync(conn, 2));
    }
    var dueOnceDone = await _dueAsync(conn);
    var woke = await _listAsync(conn, "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL AND parked_count IS NULL");
    var afterTheEnd = await _twinReaskAsync(conn, 2);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", fresh, _now);
    var forAFirstAnswerAtTheTwinLevel = await _twinReaskAsync(conn, 5);
    var dueForTheFreshOrigin = await _dueAsync(conn);

    await Assert.That(beforeAnyTwinLevelAnswer).IsEmpty().Because("no origin has answered at the twin level yet");
    await Assert.That(dueOnTheAnswers).IsEmpty().Because("the answers record that the re-ask is due and ask nothing themselves");
    await Assert.That(batches).IsEquivalentTo([$"{origin}:2:f", $"{origin}:2:f", $"{origin}:0:t"], CollectionOrdering.Matching)
      .Because("each batch reads at most its rows of the origin's, from the cursor the last one left, another origin's rows "
               + "not counted; a batch that reads fewer than it may ends the pass");
    await Assert.That(dueOnceDone).IsEquivalentTo([twinned.First, twinned.Duplicate, twinned.Last])
      .Because("every child of the twinned composite is asked again; a child with no twin and another origin's keep their waits");
    await Assert.That(woke).IsEquivalentTo([origin]).Because("and the origin's walk wakes");
    await Assert.That(afterTheEnd).IsEmpty().Because("once: a pass that ended is not run again, and a later answer does not restart it");
    await Assert.That(forAFirstAnswerAtTheTwinLevel).IsEquivalentTo([$"{fresh}:1:t"])
      .Because("an origin whose first answer of all is at the twin level is asked again too");
    await Assert.That(dueForTheFreshOrigin).Contains(freshTwinned.Last);
  }

  [Test]
  public async Task TheReversal_PutsTheReaskBackInsideTheAnswer_AndDropsTheCursor_AndTheUpgradeTakesItOutAgainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var twinned = await _twinnedCompositeAsync(conn, origin);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT unnest($1::uuid[]), $2, $3, 1
      """, new[] { twinned.First, twinned.Duplicate, twinned.Last }, origin, _now);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 1)", origin, _now);

    await _applyReversalAsync(conn, BOUNDED_TWIN_REASK);
    var objectsAfterTheReversal = await _twinReaskObjectsAsync(conn);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", origin, _now);
    var dueInsideTheAnswer = await _dueAsync(conn);
    await _applyMigrationAsync(conn, BOUNDED_TWIN_REASK);
    var objectsAfterTheUpgrade = await _twinReaskObjectsAsync(conn);

    await Assert.That(objectsAfterTheReversal).IsEquivalentTo(["column:f", "function:f"])
      .Because("the reversal drops the cursor and the batch function");
    await Assert.That(dueInsideTheAnswer).IsEquivalentTo([twinned.First, twinned.Duplicate, twinned.Last])
      .Because("and 1571's record comes back, asking the twinned composite again inside the answer");
    await Assert.That(objectsAfterTheUpgrade).IsEquivalentTo(["column:t", "function:t"]);
  }

  // ── fixture ──

  private const string BOUNDED_TWIN_REASK = "1600_ATwinsCompositeIsAskedAgainInBoundedBatches";

  private static Task<List<string>> _twinReaskObjectsAsync(NpgsqlConnection conn) => _listTextAsync(conn, """
    SELECT 'column:' || EXISTS (SELECT 1 FROM information_schema.columns
                                WHERE table_schema = 'public' AND table_name = 'wh_origin_answers_ids'
                                  AND column_name = 'twin_reask_after')::text::char
    UNION ALL
    SELECT 'function:' || (to_regprocedure('public.wh_origin_position_twin_reask(integer)') IS NOT NULL)::text::char
    """);

  private static async Task _applyReversalAsync(NpgsqlConnection conn, string name) {
    var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      $"Whizbang.Data.Postgres.MigrationReversals.{name}.down.sql") ?? throw new InvalidOperationException($"{name}'s reversal is not embedded");
    using var reader = new StreamReader(stream);
    await _executeAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
  }

  private static OriginPositionsAnswer _twinLevelAnswer(Guid origin, Guid eventId, long sequence) => new() {
    OriginServiceId = origin,
    Positions = [new OriginPosition(eventId, sequence)],
    IntegrityLevel = IntegrityCapability.SETS_ASIDE_LEGACY_TWINS,
  };

  private static async Task<int> _levelAsync(NpgsqlConnection conn, Guid origin) =>
    int.Parse((await _listTextAsync(conn, $"SELECT integrity_level::text FROM wh_origin_answers_ids WHERE origin_service_id = '{origin}'")).Single(),
      System.Globalization.CultureInfo.InvariantCulture);

  // One batch of the twin re-ask, as origin:rows read:finished.
  private static Task<List<string>> _twinReaskAsync(NpgsqlConnection conn, int maxRows) => _listTextAsync(conn, $"""
    SELECT origin_service_id::text || ':' || rows_read || ':' || finished::text::char FROM wh_origin_position_twin_reask({maxRows})
    """);

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private ServiceProvider _fillServices(int maxRowsReadPerBatch, int maxBatchesPerCycle) {
    var options = new StreamIntegrityOptions();
    options.OriginPositionFill.MaxRowsReadPerBatch = maxRowsReadPerBatch;
    options.OriginPositionFill.MaxBatchesPerCycle = maxBatchesPerCycle;
    return new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(options))
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .BuildServiceProvider();
  }
}
