// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using static Whizbang.Data.EFCore.Postgres.Tests.EventCategoryMatrix.EventCategoryScenario;

namespace Whizbang.Data.EFCore.Postgres.Tests.EventCategoryMatrix;

/// <summary>
/// The event-category matrix, sequencing rows: every category of event, produced through the path that stores it, is
/// held to the ordering and position rules (#2800, #2801), the strict order fence (#2788), the flagged-rewind carry
/// (#2811) and the replay-order catch-up (#2810). Each row is one test over every category; a category a feature leaves
/// out by design is asserted to be left out.
/// </summary>
/// <remarks>
/// Lock-in tests unless a row says otherwise: the integrity and sequencing bundle made each pass when its branches
/// merged. Each still fails if a category's path stops keeping the rule.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#every-category-of-event</docs>
[Category("Shard4")]
[Category("EventCategoryMatrix")]
public class SequencingByEventCategoryTests : EFCoreTestBase {
  /// <summary>Every category.</summary>
  public static IEnumerable<EventCategory> Categories() => AllCategories();

  private Task<EventCategoryScenario> _scenarioAsync() => StartAsync(ConnectionString, CreateDbContext);

  private static string _perspectiveOf(EventCategory category) => category == EventCategory.Collective ? COLLECTIVE : PERSPECTIVE;

  // ── #2800: queued work carries its event's stream version, and the claim follows it ─────────────────────────────

  [Test]
  [MethodDataSource(nameof(Categories))]
  public async Task QueuedWork_CarriesItsEventsStreamVersion_AndIsClaimedFromTheHead_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    var perspective = _perspectiveOf(category);
    var stored = await s.StoredVersionsAsync(stream.Stream);

    var queued = await s.VersionsAsync(
      "SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p AND processed_at IS NULL",
      stream.Stream, perspective);

    await Assert.That(queued.Count).IsGreaterThanOrEqualTo(2).Because($"precondition: {category} queues work for {perspective}");
    foreach (var (eventId, version) in queued) {
      await Assert.That(version).IsEqualTo(stored[eventId]).Because($"{category}: a queued row carries its event's stored version");
    }
    var head = queued.Values.Select(v => v!.Value).Order().Take(queued.Count - 1).ToList();
    var claimed = await _claimVersionsAsync(s, queued.Count - 1);
    await Assert.That(claimed).IsEquivalentTo(head)
      .Because($"{category}: the claim takes the stream's work from its head in version order, never by id");
  }

  [Test]
  [MethodDataSource(nameof(Categories))]
  public async Task AStreamsWork_WaitsBehindItsHeadRow_WhileThatRowIsScheduledForLater_LockInAsync(EventCategory category) {
    // 923: an event is held back while an earlier event of the same perspective is leased or scheduled, so a row put off
    // to a later time (a retry's backoff, a scheduled replay) keeps the rest of its stream behind it.
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    var head = await s.ScalarAsync<Guid>("""
      SELECT pe.event_id FROM wh_perspective_events pe JOIN wh_event_store es ON es.event_id = pe.event_id
      WHERE pe.stream_id = @s AND pe.processed_at IS NULL ORDER BY es.version LIMIT 1
      """, ("s", stream.Stream));
    await s.ExecAsync("UPDATE wh_perspective_events SET scheduled_for = NOW() + INTERVAL '1 hour' WHERE stream_id = @s AND event_id = @e",
      ("s", stream.Stream), ("e", head));

    var claimed = await _claimVersionsAsync(s, 100);

    await Assert.That(claimed).IsEmpty()
      .Because($"{category}: no later event of the stream is applied before its scheduled head");
  }

  // ── #2801: every event keeps the position the replay reads ───────────────────────────────────────────────────

  [Test]
  [MethodDataSource(nameof(Categories))]
  public async Task EveryEvent_KeepsThePositionTheReplayOrdersItBy_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);

    var rows = new List<(Guid Id, Guid? Origin, long? Sequence, long? OriginVersion)>();
    await using (var cmd = s.Command("""
      SELECT event_id, origin_service_id, origin_commit_sequence, origin_stream_version
      FROM wh_event_store WHERE stream_id = @s ORDER BY version
      """, ("s", stream.Stream)))
    await using (var r = await cmd.ExecuteReaderAsync()) {
      while (await r.ReadAsync()) {
        rows.Add((r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3)));
      }
    }

    await Assert.That(rows.Select(x => x.Id)).IsEquivalentTo(stream.EventIds, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    if (!stream.Received) {
      await Assert.That(rows.All(x => x.Origin is null)).IsTrue()
        .Because($"{category}: an event written here is ordered by its own version, which is the version it goes out with (912)");
      return;
    }
    await Assert.That(rows.All(x => x.Origin == s.Origin)).IsTrue().Because($"{category}: each received event names its origin");
    if (category == EventCategory.CompositeChildren) {
      await Assert.That(rows.Select(x => x.OriginVersion)).IsEquivalentTo(new long?[] { 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("each child of a coalesced composite carries its single's stream version, and is stored in that order (#2801)");
    } else {
      await Assert.That(rows.Select(x => x.Sequence)).IsEquivalentTo(new long?[] { 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("each child of a redelivery bundle carries its origin commit sequence, and is stored in that order");
    }
  }

  // ── #2788: a strict perspective's row write is fenced by a rewind asked for on its stream ─────────────────────────

  /// <summary>
  /// The categories a rewind can be declared from. Collective: a strict perspective with a collective event applied is
  /// refused by design (WHIZ301). Upcast: left out until the owner rules on upcast history (see
  /// <see cref="RewindableCategories"/>).
  /// </summary>
  public static IEnumerable<EventCategory> FencedCategories() => RewindableCategories().Where(c => c != EventCategory.Collective);

  /// <summary>
  /// Every category but upcast history. A rewind starts only from an event the perspective's association rows name
  /// (660's floor), and a type-change upcaster's source type is never among them, though the replay reads it through
  /// the read seam: a rewind declared from upcast history is skipped. That predates this bundle and needs a design
  /// decision (how the database learns an upcaster's source types), so it is reported, not changed here.
  /// </summary>
  public static IEnumerable<EventCategory> RewindableCategories() => AllCategories().Where(c => c != EventCategory.Upcast);

  [Test]
  [MethodDataSource(nameof(FencedCategories))]
  public async Task AStrictRowWrite_PreparedBeforeARewindOfItsStream_IsFenced_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    await _ensureCursorAsync(s, stream.Stream, PERSPECTIVE, stream.EventIds[^1]);
    var read = await s.ScalarAsync<long>(
      "SELECT COALESCE(generation, 0) FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
      ("s", stream.Stream), ("p", PERSPECTIVE));

    await s.ExecAsync("SELECT _wh_rewind_perspectives_from(@s, @p, @t, NOW())",
      ("s", new[] { stream.Stream }), ("p", new[] { PERSPECTIVE }), ("t", new[] { stream.EventIds[0] }));

    var fenced = await _holdAsync(s, stream.Stream, read);
    await Assert.That(fenced).IsEqualTo("WHF03")
      .Because($"{category}: a row write prepared under the generation read before the rewind lands nowhere");
    var current = await s.ScalarAsync<long>(
      "SELECT generation FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", ("s", stream.Stream), ("p", PERSPECTIVE));
    await Assert.That(await _holdAsync(s, stream.Stream, current)).IsNull().Because($"{category}: one prepared under the new generation lands");
  }

  [Test]
  public async Task ACollectiveEvent_IsNotFenced_ItIsRefusedForAStrictPerspective_ByDesign_LockInAsync() {
    // The collective sink writes by predicate, outside any stream's cursor: WHIZ301 refuses the pair at build and the
    // startup validator for the service-wide option (StrictPerspectiveCollectiveAnalyzerTests,
    // StrictPerspectiveCollectiveValidatorTests). Here: the sink's cursor carries no strict fence of its own to rely on.
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(EventCategory.Collective);

    var perspectiveRows = await s.ScalarAsync<long>(
      "SELECT count(*) FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p", ("s", stream.Stream), ("p", PERSPECTIVE));
    var sinkRows = await s.ScalarAsync<long>(
      "SELECT count(*) FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p", ("s", stream.Stream), ("p", COLLECTIVE));

    await Assert.That((perspectiveRows, sinkRows)).IsEqualTo((0L, 3L))
      .Because("a collective event is applied through the collective sink, never through a perspective's stream cursor");
  }

  // ── #2811: a flag with no queued work is carried ───────────────────────────────────────────────────────────────

  [Test]
  [MethodDataSource(nameof(RewindableCategories))]
  public async Task AFlagWithNoQueuedWork_IsCarried_AtItsTriggersStreamVersion_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    var perspective = _perspectiveOf(category);
    await _ensureCursorAsync(s, stream.Stream, perspective, stream.EventIds[^1]);
    var trigger = category == EventCategory.EphemeralReaped ? stream.EventIds[1] : stream.EventIds[0];
    await s.ExecAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", stream.Stream));
    await s.ExecAsync("""
      UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = @t, rewind_flagged_at = NOW()
      WHERE stream_id = @s AND perspective_name = @p
      """, ("t", stream.EventIds[0]), ("s", stream.Stream), ("p", perspective));

    await s.ExecAsync("SELECT * FROM wh_carry_flagged_rewinds(1000, INTERVAL '0 seconds', NOW())");

    var queued = await s.VersionsAsync(
      "SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p AND processed_at IS NULL",
      stream.Stream, perspective);
    if (category == EventCategory.Collective) {
      await Assert.That(queued).IsEmpty().Because("the collective sink rewinds by its own path; the carry leaves its flag alone (916)");
      return;
    }
    var stored = await s.StoredVersionsAsync(stream.Stream);
    await Assert.That(queued.Keys).IsEquivalentTo([trigger])
      .Because(category == EventCategory.EphemeralReaped
        ? "a trigger whose body was reaped is carried from its floor, the first event the replay can read"
        : $"{category}: the flag's trigger is queued, so a drain pair forms and rewinds the stream");
    await Assert.That(queued[trigger]).IsEqualTo(stored[trigger]).Because("the carried trigger is queued at its stream version (#2800)");
  }

  // ── #2810: the catch-up finds nothing to rewind in a stream stored in its replay order ─────────────────────────

  [Test]
  [MethodDataSource(nameof(Categories))]
  public async Task AStreamInItsReplayOrder_IsNotRewoundByTheCatchUp_LockInAsync(EventCategory category) {
    await using var s = await _scenarioAsync();
    var stream = await s.ProduceAsync(category);
    var perspective = _perspectiveOf(category);
    await _ensureCursorAsync(s, stream.Stream, perspective, stream.EventIds[^1]);
    await using var services = _catchUpServices(ReplayOrderCatchUpMode.Declare);

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);

    var expectedWalked = category == EventCategory.Collective ? 0 : 1;
    await Assert.That((result.Walked, result.OutOfOrder, result.Declared)).IsEqualTo((expectedWalked, 0, 0))
      .Because(category == EventCategory.Collective
        ? "the collective sink's cursor is not walked (917)"
        : $"{category}: the live apply's order is the replay's, so nothing is rewound");
  }

  // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

  private ServiceProvider _catchUpServices(ReplayOrderCatchUpMode mode, Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .AddSingleton(Options.Create(new PerspectiveWorkerOptions { ReplayOrderCatchUp = new ReplayOrderCatchUpOptions { Mode = mode } }));
    more?.Invoke(services);
    return services.BuildServiceProvider();
  }

  private static Task _ensureCursorAsync(EventCategoryScenario s, Guid stream, string perspective, Guid last) => s.ExecAsync("""
    INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status)
    VALUES (@s, @p, @l, 2)
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = EXCLUDED.last_event_id
    """, ("s", stream), ("p", perspective), ("l", last));

  private static async Task<string?> _holdAsync(EventCategoryScenario s, Guid stream, long generation) {
    try {
      await s.ExecAsync("SELECT wh_hold_cursor_generation(@s, @p, @g, NULL)", ("s", stream), ("p", PERSPECTIVE), ("g", generation));
      return null;
    } catch (PostgresException e) {
      return e.SqlState;
    }
  }

  private static async Task<List<long>> _claimVersionsAsync(EventCategoryScenario s, int maxRows) {
    var versions = new List<long>();
    await using var cmd = s.Command("""
      SELECT es.version::bigint
      FROM claim_orphaned_perspective_events(@i, NOW() + INTERVAL '5 minutes', NOW(), 10, 0, 1, @r, FALSE, NULL) c
      JOIN wh_perspective_events pe ON pe.event_work_id = c.event_work_id
      JOIN wh_event_store es ON es.event_id = pe.event_id
      ORDER BY 1
      """, ("i", (Guid)TrackedGuid.New()), ("r", maxRows));
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) {
      versions.Add(r.GetInt64(0));
    }
    return versions;
  }
}
