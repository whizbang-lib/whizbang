// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The superseded-event reaper acts by the older copy's layout (#2435, migration 2020): <c>EnvelopeOnly</c> turns the
/// copy's body into a Superseded locator and keeps its envelope, <c>RemoveOlder</c> deletes row and body, and a type with
/// neither keeps its copies whole and queued.
/// </summary>
public partial class SupersedingEventReaperSqlTests {
  // Types of their own, so each test gives them the layout it is about.
  private const string KEPT_TYPE = "Probe.Contracts.EmbeddingKept, Probe.Contracts";
  private const string HELD_TYPE = "Probe.Contracts.EmbeddingHeld, Probe.Contracts";
  private const string REMOVED_TYPE = "Probe.Contracts.EmbeddingRemoved, Probe.Contracts";
  private const int BODY_NOT_INLINE = 1024;
  private const short LOCATOR_SUPERSEDED = 3;

  [Test]
  public async Task Reap_EnvelopeOnly_KeepsTheEnvelopeWithItsVersionTimestampAndCausation_AndPointsAtTheNewerCopyAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var older = await _emitAsync(conn, _t0, (stream, KEPT_TYPE, SUPERSEDING, "k"));
    var newer = await _emitAsync(conn, _t0.AddMinutes(1), (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    // What the envelope carries, causation included: the metadata is the stored hops, correlation and causation.
    await _executeAsync(conn,
      "UPDATE wh_event_body SET metadata = metadata || jsonb_build_object('CausationId', @c::text) WHERE event_id = @e",
      ("c", ((Guid)TrackedGuid.New()).ToString()), ("e", older[0]));
    var envelopeBefore = await _envelopeAsync(conn, older[0]);
    var metadataBefore = await _textAsync(conn, "SELECT metadata::text FROM wh_event_body WHERE event_id = @e", ("e", older[0]));

    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L).Because("the older copy is converted, and a conversion is counted");

    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([older[0], newer[0]])
      .Because("the superseded event keeps its row, so the stream has no hole");
    await Assert.That(await _envelopeAsync(conn, older[0])).IsEqualTo(envelopeBefore)
      .Because("its version, timestamp, type, key and commit position are what they were");
    await Assert.That(await _textAsync(conn, "SELECT metadata::text FROM wh_event_body WHERE event_id = @e", ("e", older[0])))
      .IsEqualTo(metadataBefore).Because("the metadata stays: hops, correlation and causation");
    await Assert.That(await _textAsync(conn,
      "SELECT (event_data IS NULL)::text || '|' || locator_kind || '|' || locator_target FROM wh_event_body WHERE event_id = @e",
      ("e", older[0]))).IsEqualTo($"true|{LOCATOR_SUPERSEDED}|{newer[0]}")
      .Because("the content is gone, and the locator names the newer copy that replaced it");
    await Assert.That(await _scalarAsync(conn, "SELECT flags FROM wh_event_store WHERE event_id = @e", ("e", older[0])))
      .IsEqualTo((long)(SUPERSEDING | BODY_NOT_INLINE)).Because("the envelope says its body is not inline");
    await Assert.That(await _textAsync(conn,
      "SELECT (event_data IS NOT NULL)::text || '|' || COALESCE(locator_kind::text, 'inline') FROM wh_event_body WHERE event_id = @e",
      ("e", newer[0]))).IsEqualTo("true|inline").Because("the newest copy is untouched");
    await Assert.That(await _scalarAsync(conn, "SELECT flags FROM wh_event_store WHERE event_id = @e", ("e", newer[0])))
      .IsEqualTo((long)SUPERSEDING);
    await Assert.That(await _queuedAsync(conn)).IsEmpty().Because("a converted copy leaves the queue");
    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L).Because("and is not converted twice");
  }

  [Test]
  public async Task Reap_ATypeWithNoLayout_KeepsTheOlderCopyWholeAndQueued_AndConvertsItOnceItsTypeHasOneAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var older = await _emitAsync(conn, _t0, (stream, HELD_TYPE, SUPERSEDING, "k"));
    var newer = await _emitAsync(conn, _t0.AddMinutes(1), (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L).Because("a type with no layout keeps its older copies whole");
    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([older[0], newer[0]]);
    await Assert.That(await _textAsync(conn,
      "SELECT (event_data IS NOT NULL)::text || '|' || COALESCE(locator_kind::text, 'inline') FROM wh_event_body WHERE event_id = @e",
      ("e", older[0]))).IsEqualTo("true|inline");
    await Assert.That(await _queuedAsync(conn)).IsEquivalentTo([older[0]])
      .Because("it stays queued, for the layout its type is given later");

    // The copy was queued before its type had a layout: it is converted, never deleted.
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, HELD_TYPE);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L);
    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([older[0], newer[0]])
      .Because("a copy queued before the change is converted, not deleted");
    await Assert.That(await _textAsync(conn,
      "SELECT (event_data IS NULL)::text || '|' || locator_kind || '|' || locator_target FROM wh_event_body WHERE event_id = @e",
      ("e", older[0]))).IsEqualTo($"true|{LOCATOR_SUPERSEDED}|{newer[0]}");
    await Assert.That(await _queuedAsync(conn)).IsEmpty();
  }

  [Test]
  public async Task Reap_ALayoutTheReaperDoesNotActOn_KeepsTheOlderCopyWholeAsync() {
    await using var conn = await _openAsync();
    // 0 is SupersedeLayout.Default: no layout of this release converts or removes for it.
    await SupersedeLayoutSql.SetAsync(conn, 0, HELD_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var older = await _emitAsync(conn, _t0, (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _emitAsync(conn, _t0.AddMinutes(1), (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L);
    await Assert.That(await _queuedAsync(conn)).IsEquivalentTo([older[0]]);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_body WHERE event_id = @e AND event_data IS NOT NULL",
      ("e", older[0]))).IsEqualTo(1L);
  }

  [Test]
  public async Task Reap_RemoveOlder_DeletesTheOlderCopy_RowAndBodyAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.REMOVE_OLDER, REMOVED_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var older = await _emitAsync(conn, _t0, (stream, REMOVED_TYPE, SUPERSEDING, "k"));
    var newer = await _emitAsync(conn, _t0.AddMinutes(1), (stream, REMOVED_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L);

    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([newer[0]])
      .Because("RemoveOlder is the explicit opt-in to what every type did before: the older copy's row is removed");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_body WHERE event_id = @e", ("e", older[0]))).IsEqualTo(0L);
    await Assert.That(await _queuedAsync(conn)).IsEmpty();
  }

  [Test]
  public async Task Reap_TypesOfTwoLayoutsInOneBatch_EachFollowsItsOwnAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.REMOVE_OLDER, REMOVED_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var kept = await _emitAsync(conn, _t0, (stream, KEPT_TYPE, SUPERSEDING, "k"));
    var removed = await _emitAsync(conn, _t0.AddMinutes(1), (stream, REMOVED_TYPE, SUPERSEDING, "k"));
    var held = await _emitAsync(conn, _t0.AddMinutes(2), (stream, HELD_TYPE, SUPERSEDING, "k"));
    var newest = await _emitAsync(conn, _t0.AddMinutes(3),
      (stream, KEPT_TYPE, SUPERSEDING, "k"), (stream, REMOVED_TYPE, SUPERSEDING, "k"), (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(2L).Because("one converted and one removed; the third type has no layout");

    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([kept[0], held[0], .. newest]);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @e", ("e", removed[0]))).IsEqualTo(0L);
    await Assert.That(await _scalarAsync(conn, "SELECT flags FROM wh_event_store WHERE event_id = @e", ("e", kept[0])))
      .IsEqualTo((long)(SUPERSEDING | BODY_NOT_INLINE));
    await Assert.That(await _scalarAsync(conn, "SELECT flags FROM wh_event_store WHERE event_id = @e", ("e", held[0])))
      .IsEqualTo((long)SUPERSEDING);
    await Assert.That(await _queuedAsync(conn)).IsEquivalentTo([held[0]]);
  }

  [Test]
  public async Task Reap_EnvelopeOnly_WaitsAtTheSameGates_APendingPerspectiveKeepsTheBodyAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    await _associateAsync(conn, KEPT_TYPE, "EmbeddingView");
    var older = await _emitAsync(conn, _t0, (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _emitAsync(conn, _t0.AddMinutes(1), (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L)
      .Because("a perspective that consumes it has not processed it yet, so it still needs the body");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_body WHERE event_id = @e AND event_data IS NOT NULL",
      ("e", older[0]))).IsEqualTo(1L);

    await _executeAsync(conn, "UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = @id", ("id", older[0]));
    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L).Because("the control: once processed, the same copy is converted");
  }

  [Test]
  public async Task Emit_AThirdCopyOfAKey_QueuesTheCopyStillInline_NeverTheOneAlreadyConvertedAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var first = await _emitAsync(conn, _t0, (stream, KEPT_TYPE, SUPERSEDING, "k"));
    var second = await _emitAsync(conn, _t0.AddMinutes(1), (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L).Because("precondition: the first copy is converted");

    var third = await _emitAsync(conn, _t0.AddMinutes(2), (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _queuedAsync(conn)).IsEquivalentTo([second[0]])
      .Because("the converted copy has nothing left to give up, so a newer copy queues only the one still whole");

    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L);
    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([first[0], second[0], third[0]]);
    await Assert.That(await _textAsync(conn, "SELECT locator_target::text FROM wh_event_body WHERE event_id = @e", ("e", second[0])))
      .IsEqualTo(third[0].ToString()).Because("each copy points at the newest whole copy when it is converted");
  }

  [Test]
  public async Task Reap_ACopyAlreadyConverted_QueuedAgain_LeavesTheQueue_AndIsRemovedOnlyUnderRemoveOlderAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    var older = await _emitAsync(conn, _t0, (stream, KEPT_TYPE, SUPERSEDING, "k"));
    var newer = await _emitAsync(conn, _t0.AddMinutes(1), (stream, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L);
    // As a history walk, or an instance of an earlier release, queues it again.
    await _executeAsync(conn, "INSERT INTO wh_superseded_events (event_id, stream_id, queued_at) VALUES (@e, @s, NOW())",
      ("e", older[0]), ("s", stream));

    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L).Because("nothing is left to convert");
    await Assert.That(await _queuedAsync(conn)).IsEmpty().Because("so it leaves the queue instead of holding its head");
    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([older[0], newer[0]]);

    // The operator then opts in to removal: the envelope goes too.
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.REMOVE_OLDER, KEPT_TYPE);
    await _executeAsync(conn, "INSERT INTO wh_superseded_events (event_id, stream_id, queued_at) VALUES (@e, @s, NOW())",
      ("e", older[0]), ("s", stream));

    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L);
    await Assert.That(await _storedAsync(conn, stream)).IsEquivalentTo([newer[0]]);
  }

  [Test]
  public async Task Reap_WithNoTypeWhoseLayoutActs_ReadsNoQueue_AndReportsOkAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "DELETE FROM wh_supersede_layouts");
    var stream = (Guid)TrackedGuid.New();
    await _emitAsync(conn, _t0, (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _emitAsync(conn, _t0.AddMinutes(1), (stream, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);

    await Assert.That(await _reapStatusAsync(conn)).IsEqualTo("0|ok");
  }

  [Test]
  public async Task SetLayouts_WritesOnlyTheRowsThatDiffer_AndRemovesATypeNoLongerGivenAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "DELETE FROM wh_supersede_layouts");

    await Assert.That(await _setLayoutsAsync(conn, [KEPT_TYPE, REMOVED_TYPE], [3, 5])).IsEqualTo(2L);
    await Assert.That(await _layoutsAsync(conn)).IsEqualTo($"{KEPT_TYPE}=3,{REMOVED_TYPE}=5");
    var written = await _textAsync(conn, "SELECT string_agg(xmin::text, ',' ORDER BY event_type) FROM wh_supersede_layouts");

    await Assert.That(await _setLayoutsAsync(conn, [KEPT_TYPE, REMOVED_TYPE], [3, 5])).IsEqualTo(0L)
      .Because("a cycle that finds the table as the service resolved it writes nothing");
    await Assert.That(await _textAsync(conn, "SELECT string_agg(xmin::text, ',' ORDER BY event_type) FROM wh_supersede_layouts"))
      .IsEqualTo(written).Because("no row was rewritten");

    await Assert.That(await _setLayoutsAsync(conn, [KEPT_TYPE], [5])).IsEqualTo(2L)
      .Because("one layout changed, and one type is no longer superseding");
    await Assert.That(await _layoutsAsync(conn)).IsEqualTo($"{KEPT_TYPE}=5");

    await Assert.That(await _setLayoutsAsync(conn, [], [])).IsEqualTo(1L);
    await Assert.That(await _layoutsAsync(conn)).IsEqualTo("");
  }

  [Test]
  public async Task SetLayouts_GivenTypesAndLayoutsThatDoNotPair_IsRefusedAsync() {
    await using var conn = await _openAsync();

    await Assert.That(async () => await _setLayoutsAsync(conn, [KEPT_TYPE, REMOVED_TYPE], [3]))
      .Throws<PostgresException>().WithMessageContaining("2 event types but 1 layouts");
  }

  [Test]
  public async Task AnEventBody_WithNeitherContentNorALocator_IsRefusedAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var stored = await _emitAsync(conn, _t0, (stream, HELD_TYPE, SUPERSEDING, "k"));

    await Assert.That(async () => await _executeAsync(conn, "UPDATE wh_event_body SET event_data = NULL WHERE event_id = @e", ("e", stored[0])))
      .Throws<PostgresException>().WithMessageContaining("ck_event_body_inline_or_located");
  }

  /// <summary>
  /// The migration's reverse (lossy): the reaper removes a superseded copy again, the locator columns and the layouts
  /// table go, and a copy already converted keeps its envelope with no body. Applied again, the migration finds its
  /// objects gone and puts them back, and that copy is still stored.
  /// </summary>
  [Test]
  public async Task TheReverse_RestoresRemoval_DropsTheLocator_AndTheMigrationAppliesAgainOverItAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var converted = (Guid)TrackedGuid.New();
    var olderOfConverted = await _emitAsync(conn, _t0, (converted, KEPT_TYPE, SUPERSEDING, "k"));
    await _emitAsync(conn, _t0.AddMinutes(1), (converted, KEPT_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L).Because("precondition: one copy is converted before the rollback");
    var provider = new Whizbang.Data.Postgres.PostgresMigrationProvider();
    var migration = provider.GetMigrations().Single(m => m.Name.StartsWith("2020_", StringComparison.Ordinal));
    var reverse = provider.ReversalOf(migration)!;
    string schema(string sql) => sql.Replace("__SCHEMA__", "public", StringComparison.Ordinal);

    await _executeAsync(conn, schema(reverse.DownSql!));

    await Assert.That(reverse.Kind).IsEqualTo(Whizbang.Core.Versioning.SchemaChangeReversal.Lossy);
    await Assert.That(await _scalarAsync(conn, """
      SELECT COUNT(*) FROM information_schema.columns
      WHERE table_schema = 'public' AND table_name = 'wh_event_body' AND column_name IN ('locator_kind', 'locator_target')
      """)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM pg_class WHERE relname = 'wh_supersede_layouts'")).IsEqualTo(0L);
    await Assert.That(await _storedAsync(conn, converted)).Contains(olderOfConverted[0])
      .Because("the copy already converted keeps its envelope; its body cannot be put back");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_body WHERE event_id = @e AND event_data IS NULL",
      ("e", olderOfConverted[0]))).IsEqualTo(1L);
    var removed = (Guid)TrackedGuid.New();
    var olderOfRemoved = await _emitAsync(conn, _t0.AddMinutes(2), (removed, HELD_TYPE, SUPERSEDING, "k"));
    var newerOfRemoved = await _emitAsync(conn, _t0.AddMinutes(3), (removed, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    await Assert.That(await _reapAsync(conn)).IsEqualTo(1L).Because("the earlier reaper removes a superseded copy of any type");
    await Assert.That(await _storedAsync(conn, removed)).IsEquivalentTo([newerOfRemoved[0]]);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @e", ("e", olderOfRemoved[0]))).IsEqualTo(0L);

    await _executeAsync(conn, schema(migration.Sql));

    await Assert.That(await _scalarAsync(conn, """
      SELECT COUNT(*) FROM information_schema.columns
      WHERE table_schema = 'public' AND table_name = 'wh_event_body' AND column_name IN ('locator_kind', 'locator_target')
      """)).IsEqualTo(2L).Because("the migration is idempotent over its own reverse");
    await Assert.That(await _storedAsync(conn, converted)).Contains(olderOfConverted[0]);
    var held = (Guid)TrackedGuid.New();
    await _emitAsync(conn, _t0.AddMinutes(4), (held, HELD_TYPE, SUPERSEDING, "k"));
    await _emitAsync(conn, _t0.AddMinutes(5), (held, HELD_TYPE, SUPERSEDING, "k"));
    await _stampAsync(conn);
    await Assert.That(await _reapAsync(conn)).IsEqualTo(0L).Because("applied again, a type with no layout keeps its copies whole");
  }

  private static Task<long> _setLayoutsAsync(NpgsqlConnection conn, string[] types, short[] layouts) =>
    _scalarAsync(conn, "SELECT wh_set_supersede_layouts(@t::text[], @l::smallint[])", ("t", types), ("l", layouts));

  private static Task<string> _layoutsAsync(NpgsqlConnection conn) =>
    _textAsync(conn, "SELECT COALESCE(string_agg(event_type || '=' || layout, ',' ORDER BY event_type), '') FROM wh_supersede_layouts");

  // What an envelope row says of its event, apart from the flags: its place, time, type and key.
  private static Task<string> _envelopeAsync(NpgsqlConnection conn, Guid eventId) =>
    _textAsync(conn, """
      SELECT stream_id || '|' || version || '|' || event_type || '|' || created_at || '|' || commit_sequence || '|' || supersede_key
      FROM wh_event_store WHERE event_id = @e
      """, ("e", eventId));

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
  }
}
