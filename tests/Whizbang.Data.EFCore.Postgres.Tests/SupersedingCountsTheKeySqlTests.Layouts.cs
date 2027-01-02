// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A locator change is storage, never cleanup (#2435): a superseded copy whose body becomes a Superseded locator keeps
/// its envelope, so it stays its key's anchor where it always was, and no digest, seal or origin generation moves. A
/// service that keeps the envelope, one that removes the row and one that keeps every copy whole all count the same.
/// </summary>
/// <docs>fundamentals/events/body-locator#integrity</docs>
public partial class SupersedingCountsTheKeySqlTests {
  private const string KEPT_TYPE = "Probe.Contracts.KeySlotKept, Probe.Contracts";

  [Test]
  public async Task Reap_EnvelopeOnly_LeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    await _emitAsync(conn, stream, (KEPT_TYPE, "key-a", null), (KEPT_TYPE, "key-b", null));
    await _emitAsync(conn, stream, (KEPT_TYPE, "key-a", null));
    await _emitAsync(conn, (Guid)TrackedGuid.New(), (KEPT_TYPE, "filler-1", null), (KEPT_TYPE, "filler-2", null), (KEPT_TYPE, "filler-3", null));
    await _sealAsync(conn);
    var bucket = await _bucketAsync(conn, stream, KEPT_TYPE);
    var epochs = await _epochsAsync(conn);
    var seals = await _sealsAsync(conn);
    var answer = await _typeAnswerAsync(conn);
    var generation = await _generationAsync(conn);

    await _executeAsync(conn, "SELECT * FROM wh_reap_superseded_events(5000)");

    await Assert.That(await _countAsync(conn, stream)).IsEqualTo(3L).Because("the older copy of key-a keeps its envelope");
    await Assert.That(await _scalarAsync(conn,
      "SELECT COUNT(*) FROM wh_event_body b JOIN wh_event_store es USING (event_id) WHERE es.stream_id = @s AND b.locator_kind = 3",
      ("s", stream))).IsEqualTo(1L).Because("precondition: its body became a Superseded locator");
    await Assert.That(await _bucketAsync(conn, stream, KEPT_TYPE)).IsEqualTo(bucket)
      .Because("the digest follows eligibility, never storage: the key is counted once, as it was");
    await Assert.That(await _epochsAsync(conn)).IsEqualTo(epochs).Because("no sealed epoch is refolded");
    await Assert.That(await _sealsAsync(conn)).IsEqualTo(seals).Because("no seal is lowered or re-verified");
    await Assert.That(await _typeAnswerAsync(conn)).IsEqualTo(answer).Because("the answer a consumer compares with is unchanged");
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation)
      .Because("a locator change rewrites nothing a consumer verified");
    await Assert.That(await _scalarAsync(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s AND (supersede_slot_at IS NOT NULL OR supersede_slot_type IS NOT NULL)",
      ("s", stream))).IsEqualTo(0L).Because("the anchor is still stored, so no place is handed on");
  }

  [Test]
  public async Task AfterAnEnvelopeOnlyReap_TheHealAndTheSealRecheckFindNoDrift_AndStillFindALossAsync() {
    await using var conn = await _openAsync();
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    var stream = (Guid)TrackedGuid.New();
    await _emitAsync(conn, stream, (KEPT_TYPE, "key-a", null), (KEPT_TYPE, "key-b", null));
    await _emitAsync(conn, stream, (KEPT_TYPE, "key-a", null));
    await _emitAsync(conn, (Guid)TrackedGuid.New(), (KEPT_TYPE, "filler-1", null), (KEPT_TYPE, "filler-2", null), (KEPT_TYPE, "filler-3", null));
    await _sealAsync(conn);

    await _executeAsync(conn, "SELECT * FROM wh_reap_superseded_events(5000)");

    await Assert.That(await _healAsync(conn)).IsEqualTo(0L)
      .Because("a recompute counts the key's slot from its anchor, the converted copy, exactly as the fold did");
    var (checkedEpochs, drifted) = await _verifyEpochsAsync(conn);
    await Assert.That(checkedEpochs).IsGreaterThan(0);
    await Assert.That(drifted).IsEqualTo(0);

    await _executeAsync(conn, "DELETE FROM wh_event_store WHERE stream_id = @s AND supersede_key = 'key-b'", ("s", stream));
    await Assert.That(await _healAsync(conn)).IsEqualTo(1L)
      .Because("positive control: a key whose every copy is lost without a cut is still drift");
  }

  [Test]
  public async Task AKeyKeptAsAnEnvelope_CountsAsOneRemovedAndAsOneKeptWholeAsync() {
    await using var conn = await _openAsync();
    const string REMOVED = "Probe.Contracts.KeySlotRemoved, Probe.Contracts";
    const string WHOLE = "Probe.Contracts.KeySlotWhole, Probe.Contracts";
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, KEPT_TYPE);
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.REMOVE_OLDER, REMOVED);
    var streams = new Dictionary<string, Guid>();
    foreach (var type in new[] { KEPT_TYPE, REMOVED, WHOLE }) {
      var stream = (Guid)TrackedGuid.New();
      streams[type] = stream;
      await _emitAsync(conn, stream, (type, "key-a", null), (type, "key-b", null));
      await _emitAsync(conn, stream, (type, "key-a", null));
    }

    await _executeAsync(conn, "SELECT * FROM wh_reap_superseded_events(5000)");

    await Assert.That(await _countAsync(conn, streams[KEPT_TYPE])).IsEqualTo(3L);
    await Assert.That(await _countAsync(conn, streams[REMOVED])).IsEqualTo(2L);
    await Assert.That(await _countAsync(conn, streams[WHOLE])).IsEqualTo(3L);
    foreach (var (type, stream) in streams) {
      var (expectedLo, expectedHi) = await _slotFoldAsync(conn, (stream, type, "key-a"), (stream, type, "key-b"));
      await Assert.That(await _bucketAsync(conn, stream, type)).IsEqualTo((expectedLo, expectedHi, 2))
        .Because($"every layout folds to the same digest: two keys, each slot once ({type})");
    }
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L);
  }

  private static Task<string> _sealsAsync(NpgsqlConnection conn) =>
    _textAsync(conn, """
      SELECT COALESCE(string_agg(to_jsonb(s)::text, ',' ORDER BY to_jsonb(s)::text), '') FROM wh_digest_epoch_seals s
      """);
}
