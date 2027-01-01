// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Whizbang.Core.Archival;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The era fixtures (#3010): each writes, over a pair's real stores, the shape an earlier release left in its data, through
/// the engine's own write paths wherever those still write it, and otherwise by undoing exactly what a later release added
/// (a kept position, a recorded stream version). A scenario composes them; the era matrix names the one each era uses.
/// </summary>
internal static class EraFixtures {
  /// <summary>The purge reason a stream disposition records (#2967).</summary>
  public const string DISPOSITION_PURGE_REASON =
    "Nothing was appended to the stream for its type's IdleTtl, and its end-of-life action purges it";

  /// <summary>
  /// Both stores seal digest epochs <paramref name="width"/> positions wide, and the origin numbers its events one by one,
  /// so a history sits at the positions a scenario lays out.
  /// </summary>
  public static async Task UseEpochWidthAsync(TwoServiceHarness h, long width) {
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await TwoServiceHarness.ExecuteAsync(store, """
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', @w, 'integer', 'convergence scenario')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
        """, ("w", width.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
    await TwoServiceHarness.ExecuteAsync(h.Origin, "ALTER SEQUENCE wh_commit_seq CACHE 1");
    NpgsqlConnection.ClearPool(new NpgsqlConnection(h.Origin.ConnectionString));
  }

  /// <summary>
  /// Era "purged before positions were kept" (before migration 1175, #2967): the origin purges the streams by their
  /// disposition through the engine's purge, which carries their digest, and keeps no per-event position, as a purge did
  /// before 1175 (the positions the current purge keeps are removed).
  /// </summary>
  public static async Task PurgeBeforePositionsWereKeptAsync(TwoServiceHarness h, IReadOnlyList<Guid> streams) {
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", streams.ToArray()), ("p", (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New()), ("r", DISPOSITION_PURGE_REASON));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_purged_event_positions WHERE stream_id = ANY(@s)",
      ("s", streams.ToArray()));
  }

  /// <summary>
  /// Era "purged before a cut carried its digest" (before migration 460, #3345): weeks after it wrote its history the origin
  /// purged the streams by their disposition, as a purge did then: their events and their digest buckets went, no epoch kept
  /// a count of them and no position was kept; the purge's marker and its audit row are all that is left. The purge is dated
  /// at the history's last event and the history thirty days before that, both on the clock the pair's events are written on,
  /// so whatever the origin writes next is written after the purge.
  /// </summary>
  public static async Task PurgeBeforeCutsWereCarriedAsync(TwoServiceHarness h, IReadOnlyList<Guid> streams) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_id)
      SELECT s, '*', (SELECT MAX(es.created_at) FROM wh_event_store es), @p FROM unnest(@s) s;
      UPDATE wh_event_store SET created_at = created_at - INTERVAL '30 days';
      DELETE FROM wh_event_body WHERE event_id IN (SELECT es.event_id FROM wh_event_store es WHERE es.stream_id = ANY(@s));
      DELETE FROM wh_event_store WHERE stream_id = ANY(@s);
      DELETE FROM wh_stream_digests WHERE stream_id = ANY(@s);
      INSERT INTO wh_stream_purge_audit (purge_id, batch_index, requested_by, reason, stream_ids, row_counts)
      VALUES (@p, 0, 'stream-disposition', @r, @s, '{}'::jsonb);
      """, ("s", streams.ToArray()), ("p", TrackedGuid.New().Value), ("r", DISPOSITION_PURGE_REASON));
  }

  /// <summary>
  /// Emits <paramref name="emit"/> on the origin and checks the position the origin gave it, so a history sits exactly where
  /// a scenario lays it out.
  /// </summary>
  public static async Task<Guid> EmitAtAsync(TwoServiceHarness h, TwoServiceEmit emit, long position) {
    var id = (await h.EmitAsync(emit))[0];
    var at = await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", id));
    if (at != position) {
      throw new InvalidOperationException($"the scenario laid an event out at {position}; the origin wrote it at {at}");
    }
    return id;
  }

  /// <summary>The origin's highest position.</summary>
  public static Task<long> OriginHeadAsync(TwoServiceHarness h) =>
    TwoServiceHarness.CountAsync(h.Origin, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store");

  /// <summary>Emits the events <paramref name="make"/> builds until the origin's head is
  /// <paramref name="head"/>, collecting their ids.</summary>
  public static async Task FillToAsync(TwoServiceHarness h, long head, Func<int, TwoServiceEmit> make, List<Guid> into) {
    var step = 0;
    while (await OriginHeadAsync(h) < head) {
      into.Add((await h.EmitAsync(make(step++)))[0]);
    }
  }
  /// <summary>The reason the #2818 rule records when it excludes a duplicate held under an id its origin never stored.</summary>
  public const string DUPLICATE_RULE_REASON =
    "The origin answered this event unknown 3 times, and its stream holds the origin's copy of it (#2818)";

  /// <summary>
  /// The id a receiver derived for a composite's child before #2266 (era "legacy composite child ids"): the composite's
  /// first 80 bits, the ordinal, and SHA-256 over the type name exactly as that receiver's build rendered it, version
  /// included. No current build derives it; it is reproduced here only to write the shape that history holds.
  /// </summary>
  public static Guid LegacyChildId(Guid composite, int ordinal, string renderedTypeName) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"whizbang.composite-child.v2\n{composite:N}\n{ordinal}\n{renderedTypeName}"));
    var id = new byte[16];
    composite.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));
    id[8] = (byte)(0x80 | (id[8] & 0x3F));
    id[10] = (byte)(ordinal >> 4);
    id[11] = (byte)(((ordinal & 0x0F) << 4) | (hash[0] & 0x0F));
    Array.Copy(hash, 1, id, 12, 4);
    return new Guid(id, bigEndian: true);
  }

  /// <summary>
  /// Era "legacy composite child ids" on the origin's side (before migration 984): the origin's copies of a composite's
  /// children were written before the legacy-child boundary, and each copy's first hop names the inbound command that made
  /// the receptor emit the composite, not the composite (#2962).
  /// </summary>
  public static async Task ChildrenWrittenBeforeTheLegacyBoundaryAsync(TwoServiceHarness h, Guid command, IReadOnlyList<Guid> copies) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', @command::text)))
      WHERE event_id = ANY(@ids)
      """, ("ids", copies.ToArray()), ("command", command));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
  }

  /// <summary>
  /// Era "integrity-excluded duplicates" (#2818): the consumer holds the origin's copy of an event beside a duplicate it
  /// stored under an id the origin never stored, and the duplicate was excluded from integrity by the rule, through the
  /// engine's exclusion (<c>wh_integrity_exclude</c>) with the rule's reason and author.
  /// </summary>
  public static async Task ExcludeAsDuplicateByRuleAsync(TwoServiceHarness h, IReadOnlyList<Guid> duplicates) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_exclude(@ids, @reason, 'integrity (by rule)', NULL, @service, NOW())",
      ("ids", duplicates.ToArray()), ("reason", DUPLICATE_RULE_REASON), ("service", TwoServiceHarness.CONSUMER_NAME));
  }

  /// <summary>
  /// #3035: the consumer's legacy children are placed at their origin's copies by the engine's own fill, before a scenario
  /// changes them further: each was answered unknown three times long ago, so the next fill carries them in the held set of
  /// their prefix and the origin's answer places each and names its own id, which the fill records. Throws when the fill
  /// did not record every child.
  /// </summary>
  public static async Task PlaceLegacyChildrenAsync(TwoServiceHarness h, IReadOnlyList<Guid> held) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT id, @origin, TIMESTAMPTZ '2000-01-01', 3 FROM unnest(@ids) AS id
      ON CONFLICT (event_id) DO UPDATE SET recorded_at = EXCLUDED.recorded_at, answers = EXCLUDED.answers
      """, ("ids", held.ToArray()), ("origin", h.OriginId));
    _ = await h.RunConsumerPositionFillAsync();
    var recorded = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids)", ("ids", held.ToArray()));
    if (recorded != held.Count) {
      throw new InvalidOperationException($"the fill recorded {recorded} of {held.Count} legacy children placed with their origin's id");
    }
  }

  /// <summary>
  /// #3035, #3045: an operator excludes received events from integrity through the engine's exclusion
  /// (<c>wh_integrity_exclude</c>), as a selection or a request does, with an operator's reason and author. Throws unless
  /// every event was marked.
  /// </summary>
  public static async Task ExcludeByOperatorAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    var marked = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_exclude(@ids, 'excluded by an operator', 'operator', NULL, @service, NOW()) WHERE outcome = 'marked'",
      ("ids", events.ToArray()), ("service", TwoServiceHarness.CONSUMER_NAME));
    if (marked != events.Count) {
      throw new InvalidOperationException($"the operator's exclusion marked {marked} of {events.Count} event(s)");
    }
  }

  /// <summary>
  /// #3266, #3292: the origin loses events it delivered with their positions, before it seals their epoch and with no purge
  /// or position record (a manual cleanup, a lost write, a restore apart from its log): its rows go, and its streams' buckets
  /// are refolded from what it still holds, so its fold of the epoch no longer counts them. The consumer still holds them.
  /// </summary>
  public static async Task LoseOnTheOriginAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    var lost = events.ToArray();
    var streams = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT count(DISTINCT stream_id) FROM wh_event_store WHERE event_id = ANY(@e)", ("e", lost));
    if (streams == 0) {
      throw new InvalidOperationException("the origin holds none of the events to lose");
    }
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      CREATE TEMP TABLE _lost_streams ON COMMIT DROP AS SELECT DISTINCT stream_id FROM wh_event_store WHERE event_id = ANY(@e);
      DELETE FROM wh_event_store WHERE event_id = ANY(@e);
      DELETE FROM wh_stream_digests WHERE stream_id IN (SELECT stream_id FROM _lost_streams);
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(s.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(s.scope ->> 't', '')), array_agg(s.event_type), array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW())
      FROM wh_event_store s WHERE s.stream_id IN (SELECT stream_id FROM _lost_streams);
      """, ("e", lost));
  }

  /// <summary>
  /// #3292, the marks a release before 1596 wrote: an operator's exclusion of a positioned copy marked it held at the
  /// origin's position it carries (state 1), whatever the origin had answered of it. That is the only difference from what
  /// the exclusion writes today, so the fixture excludes through the engine and restates the marks held, with the origin's
  /// counts recomputed from them as 663 left them.
  /// </summary>
  public static async Task ExcludeAsAnEarlierReleaseDidAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    await ExcludeByOperatorAsync(h, events);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_integrity_exclusions SET origin_state = 1 WHERE event_id = ANY(@e) AND origin_commit_sequence IS NOT NULL;
      SELECT _wh_integrity_exclusion_recount(ARRAY(SELECT DISTINCT origin_service_id FROM wh_integrity_exclusions WHERE event_id = ANY(@e)), NOW());
      """, ("e", events.ToArray()));
  }

  /// <summary>
  /// Era "streams archived before their history arrived" (#2993): the consumer archives a stream through the engine's
  /// archive store while it still lacks some of the origin's events of it.
  /// </summary>
  public static async Task ArchiveOnConsumerAsync(TwoServiceHarness h, Guid stream) {
    await using var source = NpgsqlDataSource.Create(h.Consumer.ConnectionString);
    var result = await new PostgresTableArchiveStore(source.OpenConnectionAsync).WriteAsync(ArchiveBatch.WholeStream(stream));
    if (result.Status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"the consumer did not archive {stream}: {result.Status}");
    }
  }

  /// <summary>
  /// The consumer ended the streams (#3416): each is sealed and its disposition due at <paramref name="now"/>, and a cut
  /// removes only sealed history, the setting a host with sealing on writes. The engine's disposition step takes them from there.
  /// </summary>
  public static async Task EndOnConsumerAsync(TwoServiceHarness h, IReadOnlyList<Guid> streams, DateTimeOffset now) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'true', 'boolean', 'convergence scenario')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_stream_lifecycle SET state = 'Sealed', sealed_at = @now, sealed_reason = 'convergence scenario', disposition_due_at = @now
      WHERE stream_id = ANY(@s)
      """, ("s", streams.ToArray()), ("now", now));
    var ended = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = ANY(@s) AND state = 'Sealed'", ("s", streams.ToArray()));
    if (ended != streams.Count) {
      throw new InvalidOperationException($"the consumer's ledger holds {ended} of the {streams.Count} streams it ended");
    }
  }

  /// <summary>
  /// The carried detail of a stream's cut has passed its resting period (#3037): its cut is dated past the
  /// <c>CarriedDetail</c> rest (14 days by default; the database measures it on its own clock, which no injected clock
  /// moves), and the engine's roll-off (<c>wh_roll_off_carried_detail</c>, which the maintenance cycle runs) clears it.
  /// </summary>
  public static async Task RollOffCarriedDetailAsync(TwoServiceStore store, Guid stream) {
    await TwoServiceHarness.ExecuteAsync(store,
      "UPDATE wh_stream_digests SET carried_at = NOW() - INTERVAL '15 days' WHERE stream_id = @s AND carried_at IS NOT NULL", ("s", stream));
    await TwoServiceHarness.ExecuteAsync(store, "SELECT wh_roll_off_carried_detail(INTERVAL '14 days', 1000)");
    var kept = await TwoServiceHarness.CountAsync(store,
      "SELECT count(*) FROM wh_stream_digests WHERE stream_id = @s AND carried_lo IS NOT NULL AND carried_count <> 0", ("s", stream));
    if (kept != 0) {
      throw new InvalidOperationException($"the roll-off kept the carried detail of {kept} bucket(s) of {stream}");
    }
  }

  /// <summary>
  /// Era "deduplication rows past retention" (#3007): the consumer's deduplication rows of the events were written longer
  /// ago than <c>dedup_retention_days</c>, and the engine's maintenance purged them, so a redelivery of any of them is a
  /// first observation again.
  /// </summary>
  public static async Task AgeDeduplicationPastRetentionAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_message_deduplication
      SET first_seen_at = NOW() - make_interval(days => COALESCE(
            (SELECT setting_value::int FROM wh_settings WHERE setting_key = 'dedup_retention_days'), 30) + 1)
      WHERE message_id = ANY(@ids)
      """, ("ids", events.ToArray()));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT count(*) FROM perform_maintenance()");
    var left = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_message_deduplication WHERE message_id = ANY(@ids)", ("ids", events.ToArray()));
    if (left != 0) {
      throw new InvalidOperationException($"the engine's maintenance kept {left} deduplication row(s) past their retention");
    }
  }

  /// <summary>
  /// #3044: the events wait in the consumer's inbox, unclaimed, longer than <c>stuck_inbox_retention_days</c>, and the
  /// engine's maintenance purges them as stuck inbox rows: the arrivals' deduplication rows were committed with the inbox
  /// rows, and the events were never stored.
  /// </summary>
  public static async Task PurgeAsStuckInboxRowsAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    await h.DeliverToTheInboxWithoutClaimingAsync(events);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_inbox_state SET received_at = NOW() - make_interval(days => COALESCE(
            (SELECT setting_value::int FROM wh_settings WHERE setting_key = 'stuck_inbox_retention_days'), 7) + 1),
          instance_id = NULL, lease_expiry = NULL
      WHERE message_id = ANY(@ids)
      """, ("ids", events.ToArray()));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT count(*) FROM perform_maintenance()");
    var left = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_inbox WHERE message_id = ANY(@ids)",
      ("ids", events.ToArray()));
    if (left != 0) {
      throw new InvalidOperationException($"the engine's maintenance kept {left} stuck inbox row(s) past their retention");
    }
  }

  /// <summary>
  /// #3044: the events reach the consumer's inbox and the inbox rows are lost from outside the engine before any claim
  /// stores them (a lost write): the deduplication rows outlive them. Recorded as damage
  /// (<see cref="ConvergencePair.ExternalDamage"/>).
  /// </summary>
  public static async Task LoseFromTheInboxAsync(ConvergencePair pair, IReadOnlyList<Guid> events) {
    await pair.Harness.DeliverToTheInboxWithoutClaimingAsync(events);
    await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
      DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids);
      DELETE FROM wh_inbox WHERE message_id = ANY(@ids);
      """, ("ids", events.ToArray()));
    pair.ExternalDamage.UnionWith(events);
  }

  /// <summary>
  /// #3044: the consumer's deduplication rows of the events are <paramref name="daysOld"/> days old, and the engine's
  /// maintenance has run over them: rows younger than <c>dedup_retention_days</c> stay, as the check here requires.
  /// </summary>
  public static async Task AgeDeduplicationWithinRetentionAsync(TwoServiceHarness h, IReadOnlyList<Guid> events, int daysOld) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_message_deduplication SET first_seen_at = NOW() - make_interval(days => @d) WHERE message_id = ANY(@ids)
      """, ("ids", events.ToArray()), ("d", daysOld));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT count(*) FROM perform_maintenance()");
    var left = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_message_deduplication WHERE message_id = ANY(@ids)", ("ids", events.ToArray()));
    if (left != events.Count) {
      throw new InvalidOperationException($"the engine's maintenance purged {events.Count - left} deduplication row(s) inside their retention");
    }
  }

  /// <summary>
  /// #3044: the consumer's stored copies of the events are removed and their deduplication rows kept, as a manual cleanup,
  /// a lost write or an event store restored apart from its deduplication leaves them; the streams' buckets are refolded
  /// from what the store still holds, as the fold over the remaining rows reads them. Recorded as damage
  /// (<see cref="ConvergencePair.ExternalDamage"/>).
  /// </summary>
  public static async Task RemoveConsumersCopiesKeepingDeduplicationAsync(ConvergencePair pair, IReadOnlyList<Guid> events) {
    var h = pair.Harness;
    pair.ExternalDamage.UnionWith(events);
    var streams = new List<Guid>();
    await using (var conn = await IntegrityServiceNode.OpenAsync(h.Consumer)) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT DISTINCT stream_id FROM wh_event_store WHERE event_id = ANY(@e)";
      cmd.Parameters.AddWithValue("e", events.ToArray());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        streams.Add(reader.GetGuid(0));
      }
    }
    if (streams.Count == 0) {
      throw new InvalidOperationException("the consumer holds none of the events to remove");
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "DELETE FROM wh_event_store WHERE event_id = ANY(@e)", ("e", events.ToArray()));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      DELETE FROM wh_stream_digests WHERE stream_id = ANY(@s);
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(s.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(s.scope ->> 't', '')), array_agg(s.event_type), array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW())
      FROM wh_event_store s WHERE s.stream_id = ANY(@s);
      """, ("s", streams.ToArray()));
    var kept = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_message_deduplication WHERE message_id = ANY(@e)", ("e", events.ToArray()));
    if (kept != events.Count) {
      throw new InvalidOperationException($"removing the copies took {events.Count - kept} deduplication row(s) with them");
    }
  }

  /// <summary>
  /// Era "commit sequences stamped before migration 197" (#1352): the origin's stamps of two events of one stream run
  /// against their stream versions, as the stamper before 197 left them. Run before the origin closes the epochs the two
  /// positions fall in, as such history was stamped long before any epoch over it closed.
  /// </summary>
  public static async Task InvertStampsAsBeforeMigration197Async(TwoServiceHarness h, Guid earlier, Guid later) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      DO $$
      DECLARE a BIGINT; b BIGINT;
      BEGIN
        SELECT commit_sequence INTO a FROM wh_event_store WHERE event_id = '{0}';
        SELECT commit_sequence INTO b FROM wh_event_store WHERE event_id = '{1}';
        UPDATE wh_event_store SET commit_sequence = -a WHERE event_id = '{0}';
        UPDATE wh_event_store SET commit_sequence = a WHERE event_id = '{1}';
        UPDATE wh_event_store SET commit_sequence = b WHERE event_id = '{0}';
      END $$
      """.Replace("{0}", earlier.ToString(), StringComparison.Ordinal).Replace("{1}", later.ToString(), StringComparison.Ordinal));
    // The consumer received the stamps the origin had: copies it holds carry the inverted ones too.
    foreach (var id in new[] { earlier, later }) {
      var stamp = await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @e", ("e", id));
      await TwoServiceHarness.ExecuteAsync(h.Consumer,
        "UPDATE wh_event_store SET origin_commit_sequence = @s WHERE event_id = @e AND origin_commit_sequence IS NOT NULL", ("s", stamp), ("e", id));
    }
  }

  /// <summary>
  /// Era "received without an origin stream version" (before #2800): the consumer receives the events with the origin's
  /// position and without the version the origin appended them at, as the wire carried them before migration 912.
  /// </summary>
  public static Task<List<Guid>> DeliverWithoutOriginStreamVersionAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) =>
    h.DeliverAsync(events, withSequence: true, withStreamVersion: false);

  /// <summary>
  /// Era "received without an origin position": the consumer receives the events with no origin commit sequence, as an
  /// origin that did not stamp one sent them (#2544 fills them later).
  /// </summary>
  public static Task<List<Guid>> DeliverWithoutOriginPositionAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) =>
    h.DeliverAsync(events, withSequence: false, withStreamVersion: true);

  /// <summary>
  /// Era "legacy composite child ids" (#2962), both sides: the origin's copies of a composite's children are written before
  /// the boundary with first hops naming <paramref name="command"/>, and the consumer holds each under the id it derived
  /// before #2266 from <paramref name="olderRendering"/>, without a position. Returns the consumer's ids.
  /// </summary>
  public static async Task<Guid[]> HoldChildrenUnderLegacyIdsAsync(
      TwoServiceHarness h, Guid command, Guid composite, IReadOnlyList<Guid> copies, string olderRendering) {
    await ChildrenWrittenBeforeTheLegacyBoundaryAsync(h, command, copies);
    var held = new Guid[copies.Count];
    for (var k = 0; k < copies.Count; k++) {
      held[k] = LegacyChildId(composite, k, olderRendering);
      _ = await h.DeliverUnderAsync(copies[k], held[k], withSequence: false);
    }
    return held;
  }


  /// <summary>
  /// Era "legacy composite child ids, bodies the receiver rendered" (#3242): as
  /// <see cref="HoldChildrenUnderLegacyIdsAsync(TwoServiceHarness, Guid, Guid, IReadOnlyList{Guid}, string)"/>, for the children
  /// <paramref name="held"/> names, each under the id the receiver derived before #2266 from its own older rendering of the
  /// child's type. A child given a receiver body is stored with that body: the one the receiver rendered from the composite
  /// as published, which differs from the origin's stored body in the fields the origin stamped at store time. Returns the
  /// consumer's ids in the order of <paramref name="held"/>.
  /// </summary>
  public static async Task<Guid[]> HoldChildrenUnderLegacyIdsWithReceiverBodiesAsync(
      TwoServiceHarness h, Guid command, Guid composite, IReadOnlyList<Guid> copies,
      IReadOnlyList<(int Ordinal, string OlderRendering, string? ReceiverBody)> held) {
    await ChildrenWrittenBeforeTheLegacyBoundaryAsync(h, command, copies);
    var ids = new Guid[held.Count];
    for (var i = 0; i < held.Count; i++) {
      var (ordinal, rendering, body) = held[i];
      ids[i] = LegacyChildId(composite, ordinal, rendering);
      _ = await h.DeliverUnderAsync(copies[ordinal], ids[i], withSequence: false, payload: body);
    }
    return ids;
  }

  /// <summary>
  /// Era "legacy composite child ids", placed before migration 1192 kept origin ids (#2991, #3067): the origin's copies of a
  /// composite's children are written before the boundary, and the consumer holds the ones it consumes under the ids it
  /// derived before #2266 from each child's older rendering, at the origin's positions, as a fill before 1192 placed them:
  /// with no origin id recorded. Each is stamped as composite fan-out stamps every child it expands
  /// (<c>EventFlags.NoRebroadcast</c>). <paramref name="copies"/> are the composite's children by ordinal; returns the
  /// consumer's ids in the order of <paramref name="held"/>.
  /// </summary>
  public static async Task<Guid[]> HoldChildrenPlacedBeforeTheirOriginIdsWereKeptAsync(
      TwoServiceHarness h, Guid command, Guid composite, IReadOnlyList<Guid> copies,
      IReadOnlyList<(int Ordinal, string OlderRendering)> held) {
    await ChildrenWrittenBeforeTheLegacyBoundaryAsync(h, command, copies);
    var ids = new Guid[held.Count];
    for (var i = 0; i < held.Count; i++) {
      var (ordinal, rendering) = held[i];
      ids[i] = LegacyChildId(composite, ordinal, rendering);
      _ = await h.DeliverUnderAsync(copies[ordinal], ids[i], withSequence: true);
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 4 WHERE event_id = ANY(@ids)", ("ids", ids));
    return ids;
  }

  /// <summary>
  /// Era "written here, stored under another origin" (before migration 594, #2573): the origin holds events it wrote as if
  /// it had received them from <paramref name="from"/>, refolded by lane as that release stored them.
  /// </summary>
  public static async Task RecordOwnEventsAsReceivedAsync(TwoServiceHarness h, IReadOnlyList<Guid> events, Guid from) {
    foreach (var id in events) {
      await h.RecordAsReceivedOnTheOriginAsync(id, from);
    }
  }

  /// <summary>
  /// #3047, the deployed lane split: the consumer holds copies of the origin's events under ids the origin never wrote as its
  /// own (a composite's children under their legacy ids), each copy's first hop naming the origin that wrote it and caused
  /// by <paramref name="composite"/>, as the deployed copies' routes record. An earlier consumer release then answered a
  /// repair with every event it held of the stream, all named as its own, so the origin stores these copies under the
  /// consumer's lane: it emits them under the same ids and records them as received from the consumer, each copy's first
  /// hop naming the consumer that sent it.
  /// </summary>
  public static async Task ShipCopiesBackToTheOriginAsync(
      TwoServiceHarness h, Guid composite, IReadOnlyList<(Guid Id, TwoServiceEmit Emit)> copies) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(
        jsonb_build_object('ca', @composite::text, 'si', jsonb_build_object('sn', @writer::text))))
      WHERE event_id = ANY(@ids)
      """, ("ids", copies.Select(c => c.Id).ToArray()), ("composite", composite), ("writer", TwoServiceHarness.ORIGIN_NAME));
    foreach (var (id, emit) in copies) {
      _ = await h.EmitAsync(emit with { Id = id });
      await h.RecordAsReceivedOnTheOriginAsync(id, h.ConsumerId);
    }
    // The copy the origin received carried the consumer's hop first, as the shipped-back copies' routes record.
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(
        jsonb_build_object('ca', @composite::text, 'si', jsonb_build_object('sn', @sender::text))))
      WHERE event_id = ANY(@ids)
      """, ("ids", copies.Select(c => c.Id).ToArray()), ("composite", composite), ("sender", TwoServiceHarness.CONSUMER_NAME));
  }

  /// <summary>
  /// #3047: an earlier release's lane return (#2657, #2943) took <paramref name="events"/>, copies of the origin's events
  /// the origin holds under the consumer's lane, for the consumer's own and moved them into the consumer's local lane, with
  /// no origin and no origin position, refolded by lane.
  /// </summary>
  public static async Task ReturnToTheConsumersOwnLaneAsAnEarlierReleaseDidAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = ANY(@e)",
      ("e", events.ToArray()));
    await _refoldStreamsOfAsync(h.Consumer, events);
  }

  /// <summary>
  /// #3047: the consumer writes history of its own (<paramref name="make"/>) until its store's head passes
  /// <paramref name="head"/>, so its own lane closes and seals epochs over what it received before.
  /// </summary>
  public static async Task FillConsumerToAsync(TwoServiceHarness h, long head, Func<int, TwoServiceEmit> make) {
    var step = 0;
    while (await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store") < head) {
      _ = await h.EmitOnConsumerAsync(make(step++));
    }
  }

  /// <summary>
  /// #3047: the consumer's own-lane rows whose first hop names the origin, the service that wrote them: events another
  /// service wrote, held as this service's own.
  /// </summary>
  public const string ORIGIN_WRITTEN_IN_THE_CONSUMERS_LANE = """
    SELECT count(*) FROM wh_event_store e JOIN wh_event_body b ON b.event_id = e.event_id
    WHERE e.origin_service_id IS NULL
      AND _wh_first_hop_service(e.event_id, b.metadata) = lower(btrim(@writer))
    """;

  /// <summary>
  /// Era "misattributed origin" (#2116): the consumer holds received events of a type under <paramref name="wrongOrigin"/>,
  /// a service that does not own the type, beside the rest of the type under its real origin. Their stream buckets are
  /// refolded by lane, as a store that recorded them so folded them.
  /// </summary>
  public static async Task MisattributeToAnotherOriginAsync(TwoServiceHarness h, IReadOnlyList<Guid> events, Guid wrongOrigin) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET origin_service_id = @o WHERE event_id = ANY(@e)", ("o", wrongOrigin), ("e", events.ToArray()));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      DELETE FROM wh_stream_digests d USING wh_event_store e WHERE e.event_id = ANY(@e) AND d.stream_id = e.stream_id;
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(s.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(s.scope ->> 't', '')), array_agg(s.event_type), array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW())
      FROM wh_event_store s WHERE s.stream_id IN (SELECT stream_id FROM wh_event_store WHERE event_id = ANY(@e));
      """, ("e", events.ToArray()));
  }

  /// <summary>
  /// Era "origin history only in its archive" (#2970): the origin archives a stream through the engine's archive store
  /// before the consumer received all of it.
  /// </summary>
  public static async Task ArchiveOnOriginAsync(TwoServiceHarness h, Guid stream) {
    await using var source = NpgsqlDataSource.Create(h.Origin.ConnectionString);
    var result = await new PostgresTableArchiveStore(source.OpenConnectionAsync).WriteAsync(ArchiveBatch.WholeStream(stream));
    if (result.Status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"the origin did not archive {stream}: {result.Status}");
    }
  }

  /// <summary>
  /// Era "object-store archives before positions were kept" (before migration 800, #2701): the origin archives a stream to
  /// its object store through the engine's coordinator, and the position index that coordinator keeps since 800 is taken
  /// away, as an archive written before it holds none: the manifest marks the object unindexed and no position is recorded.
  /// The pair must run with object archives.
  /// </summary>
  public static async Task ArchiveToObjectsBeforePositionsWereKeptAsync(TwoServiceHarness h, Guid stream) {
    var status = await h.ArchiveWholeStreamAsync(h.Origin, stream);
    if (status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"the origin did not archive {stream} to its objects: {status}");
    }
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "UPDATE wh_archive_manifest SET positions_indexed = false, carried_indexed = false WHERE stream_id = @s", ("s", stream));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_archived_event_positions WHERE stream_id = @s", ("s", stream));
  }

  /// <summary>
  /// Era "purged before purge markers were kept": the origin purges the streams through the engine's purge, and the markers
  /// a later release writes beside its audit are taken away, as a purge before them left only its audit record.
  /// </summary>
  public static async Task PurgeBeforeMarkersWereKeptAsync(TwoServiceHarness h, IReadOnlyList<Guid> streams) {
    await PurgeBeforePositionsWereKeptAsync(h, streams);
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_stream_purge_markers WHERE stream_id = ANY(@s)", ("s", streams.ToArray()));
  }

  /// <summary>
  /// Era "received streams stored out of their origin's order" (#1629): the consumer receives an event of a stream after a
  /// later one of the same stream already arrived, so it stores the two in the order they arrived, not the origin's.
  /// </summary>
  public static Task<List<Guid>> DeliverAfterALaterEventAsync(TwoServiceHarness h, IReadOnlyList<Guid> late) =>
    h.DeliverAsync(late, withSequence: true, withStreamVersion: false);

  /// <summary>
  /// Era "streams before lifecycle rows were kept": the consumer holds the stream's events and no lifecycle row for it, as
  /// a store before the lifecycle ledger held them.
  /// </summary>
  public static Task RemoveLifecycleRowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, "DELETE FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));

  /// <summary>
  /// Era "digests before id lanes were kept" (before migration 336): the consumer's stream buckets hold their hash lanes and
  /// no id lanes, as a fold before 336 wrote them.
  /// </summary>
  public static Task RemoveIdLanesAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_stream_digests SET id_lo = NULL, id_hi = NULL WHERE stream_id = @s", ("s", stream));

  /// <summary>
  /// #3044, era "a cut that recorded no floor" (before migration 460): <paramref name="side"/> cuts the stream's prefix
  /// through <paramref name="through"/> with the engine's truncate, and the floor (460) and first-event time (358) the cut
  /// keeps today are taken away, as a cut before them left neither. With <paramref name="keepArchive"/> the cut archives
  /// what it removes and the archive stays, local evidence of the cut; without it the carried lanes are emptied too, so
  /// nothing on that side says the stream was cut. The bucket's digest still describes the whole stream either way, as a
  /// side that compares equal holds it.
  /// </summary>
  public static async Task CutWithoutAFloorAsync(TwoServiceStore side, Guid stream, long through, bool keepArchive) {
    await using (var conn = await IntegrityServiceNode.OpenAsync(side)) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT truncate_status FROM wh_truncate_stream_prefix(@s, @t, @a)";
      cmd.Parameters.AddWithValue("s", stream);
      cmd.Parameters.AddWithValue("t", through);
      cmd.Parameters.AddWithValue("a", keepArchive);
      var status = (string?)await cmd.ExecuteScalarAsync();
      if (status != "truncated") {
        throw new InvalidOperationException($"the cut of {stream} through {through} did not run: {status}");
      }
    }
    await TwoServiceHarness.ExecuteAsync(side,
      "UPDATE wh_stream_lifecycle SET truncated_through_version = NULL, first_event_at = NULL WHERE stream_id = @s", ("s", stream));
    if (!keepArchive) {
      await TwoServiceHarness.ExecuteAsync(side, """
        UPDATE wh_stream_digests
        SET carried_lo = 0, carried_hi = 0, carried_count = 0, carried_id_lo = 0, carried_id_hi = 0, carried_at = NULL
        WHERE stream_id = @s
        """, ("s", stream));
    }
  }

  /// <summary>
  /// #3044: the consumer is upgraded past the release that classifies the streams whose start no cut recorded: the one-time
  /// classification the upgrade runs (<c>wh_classify_stream_starts</c>) runs over the consumer's store as it now stands.
  /// </summary>
  public static Task ClassifyStreamStartsAsTheUpgradeDoesAsync(TwoServiceHarness h) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT wh_classify_stream_starts()");

  /// <summary>
  /// Era "archived before cuts carried their digest" (before migration 460, #2363): the consumer archives the stream as an
  /// archive before 460 did. That archive carried nothing: it removed the stream's digest buckets outright, recorded nothing
  /// removed in any epoch, refolded the sealed epochs it covered over their surviving events and bumped the generation.
  /// The current archive carries instead, so exactly what it carried is undone: the stream's buckets go, the removed rows of
  /// its events are taken back out of their epochs, its carried keys and unplaced carried events go, the epochs it covered
  /// are refolded and the generation bumped. Zeroing the carried columns alone (the fixture before #3037) left the
  /// events in the bucket and in their epochs' removed rows, a shape no release wrote: a restore of it counted them twice.
  /// </summary>
  public static async Task ArchiveBeforeCutsCarriedTheirDigestAsync(TwoServiceHarness h, Guid stream) {
    await ArchiveOnConsumerAsync(h, stream);
    const string archived = """
      SELECT COALESCE(a.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid) AS lane,
             COALESCE(a.scope ->> 't', '') AS tenant, a.event_type AS ty, a.event_id,
             CASE WHEN a.origin_service_id IS NULL THEN a.commit_sequence ELSE a.origin_commit_sequence END AS pos
      FROM wh_event_archive a WHERE a.stream_id = @s
      """;
    await TwoServiceHarness.ExecuteAsync(h.Consumer, $"""
      UPDATE wh_digest_epoch_removed r
      SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n
      FROM (
        SELECT e.lane, e.tenant, e.ty, e.pos / _wh_epoch_width(e.lane) AS epoch,
               bit_xor(_wh_digest_lane(e.event_id, 0)) AS lo, bit_xor(_wh_digest_lane(e.event_id, 1)) AS hi, count(*)::int AS n
        FROM ({archived}) e WHERE e.pos IS NOT NULL GROUP BY 1, 2, 3, 4
      ) x
      WHERE r.origin_service_id = x.lane AND r.scope_tenant = x.tenant AND r.event_type = x.ty AND r.epoch_id = x.epoch
      """, ("s", stream));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      DELETE FROM wh_digest_epoch_removed WHERE removed_count <= 0 AND removed_lo = 0 AND removed_hi = 0;
      DELETE FROM wh_stream_digests WHERE stream_id = @s;
      DELETE FROM wh_carried_slots WHERE stream_id = @s;
      DELETE FROM wh_unplaced_carried_events WHERE event_id IN (SELECT event_id FROM wh_event_archive WHERE stream_id = @s);
      """, ("s", stream));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, $"""
      SELECT _wh_refold_epochs_covering(e.lane, min(e.pos), max(e.pos))
      FROM ({archived}) e WHERE e.pos IS NOT NULL GROUP BY e.lane
      """, ("s", stream));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT _wh_bump_origin_generation()");
  }

  /// <summary>
  /// Era "restored after roll-off under the legacy uncarry" (before migration 1255, #3037, #3072): the consumer archives the
  /// stream, its carried detail rolls off, and a release before 1255 restores it: <c>_wh_uncarry_restored</c> as 1255's
  /// reverse brings it back judges the bucket short, so the restore folds the events into the bucket a second time, leaves
  /// them in their epochs' removed part and refolds those epochs. Then the consumer is upgraded: 1255's definition again,
  /// and the migration that starts the walk marking such buckets (1312), run as on a store that never ran it.
  /// </summary>
  public static async Task RestoreAfterRollOffUnderTheLegacyUncarryAsync(TwoServiceHarness h, Guid stream) {
    await ArchiveOnConsumerAsync(h, stream);
    await RollOffCarriedDetailAsync(h.Consumer, stream);
    await _applyMigrationAsync(h.Consumer, "MigrationReversals.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.down.sql");
    await _applyMigrationAsync(h.Consumer, "MigrationReversals.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.down.sql");
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));
    await _applyMigrationAsync(h.Consumer, "Migrations.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.sql");
    await _applyMigrationAsync(h.Consumer, "Migrations.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.sql");
    await _upgradeDigestRepairsAsync(h);
  }

  /// <summary>
  /// The migrations an upgrade from a release before round 11's digest repairs applies, in run order, to a store that never
  /// ran them: the doubled-bucket mark (1312), what gives the doubled events' removal back (1319), the walk of the
  /// rolled-off buckets alone (1520, #3223), and every later migration that redefines what they define, found as the
  /// migration runner finds them (<see cref="MigrationRedefinitionClosure"/> over each file's
  /// <see cref="MigrationObjectExtractor"/> objects). So the replay ends every object on the definition production runs:
  /// 1442's group check and give-back, 1621's walk (#3237), and whatever a later file redefines next.
  /// </summary>
  internal static readonly string[] DigestRepairUpgrade = _withLaterDefinitions([
    "1312_ABucketAnOlderRestoreCountedTwiceIsRepaired", "1319_ARestoredEventsRemovalIsGivenBackWhereItsCutPutIt",
    "1520_TheDoubledBucketWalkVisitsOnlyRolledOffBuckets"]);

  /// <summary><paramref name="upgrade"/> and every later migration sharing an object with it, to the fixed point, in run
  /// order: the set the migration runner re-runs when it runs these.</summary>
  private static string[] _withLaterDefinitions(string[] upgrade) {
    var migrations = new PostgresMigrationProvider().GetMigrations();
    var closure = MigrationRedefinitionClosure.Expand(
      [.. migrations.Select(m => (m.Name, (IReadOnlyCollection<string>)MigrationObjectExtractor.Extract(m.Sql).Objects))], upgrade);
    return [.. migrations.Select(m => m.Name).Where(closure.Contains)];
  }

  /// <summary>
  /// Era "received without positions, archived, then restored under the legacy uncarry" (#3074, the epoch half of #3072):
  /// the consumer holds received events of two types with no origin position, and a cut under 557's rule (before 801 held
  /// such a cut) archives their streams, carrying them into the removed row at epoch -1. The fill then places the events
  /// of some of the archived streams into their epochs (801's record, the origin's answer). The carried detail rolls off,
  /// and a release before 1255 restores half of the streams, placed and unplaced alike: it deletes their placement records,
  /// judges the buckets short, folds the events in a second time and leaves every removal where it sat. The fill gives the
  /// restored events their positions, and the consumer is upgraded.
  /// </summary>
  public static async Task ReceiveUnpositionedArchiveAndRestoreUnderTheLegacyUncarryAsync(TwoServiceHarness h) {
    var entries = Enumerable.Range(0, 4).Select(_ => TrackedGuid.New().Value).ToArray();
    var steps = Enumerable.Range(0, 2).Select(_ => TrackedGuid.New().Value).ToArray();
    var events = new Dictionary<Guid, Guid[]>();
    foreach (var stream in entries) {
      events[stream] = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)), ConvergenceEmit.Of(stream, new EntryAppended(stream, 2)));
    }
    foreach (var stream in steps) {
      events[stream] = await h.EmitAsync(ConvergenceEmit.Of(stream, new StepRecorded(stream, 0)), ConvergenceEmit.Of(stream, new StepRecorded(stream, 1)));
    }
    _ = await h.DeliverAsync([.. events.Values.SelectMany(e => e)], withSequence: false, withStreamVersion: true);

    // 557's rule: a held, unpositioned received event did not hold a cut. The consumer forgets its audited origins while
    // it archives, as no release before 801 consulted them.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      CREATE TABLE era_audited_origins AS SELECT * FROM wh_integrity_known_origins;
      DELETE FROM wh_integrity_known_origins;
      """);
    foreach (var stream in events.Keys) {
      await ArchiveOnConsumerAsync(h, stream);
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_known_origins SELECT * FROM era_audited_origins;
      DROP TABLE era_audited_origins;
      """);

    // The fill places the archived events of some streams into the epochs their origin positions name.
    Guid[] placed = [.. events[entries[0]], .. events[entries[1]], .. events[steps[0]]];
    var positions = await _originPositionsAsync(h, placed);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT _wh_place_carried_events(@o, @e, @p, NOW())",
      ("o", h.OriginId), ("e", placed), ("p", placed.Select(id => positions[id]).ToArray()));

    foreach (var stream in events.Keys) {
      await RollOffCarriedDetailAsync(h.Consumer, stream);
    }

    // A release before 1255 restores half of the streams: placed (entries[0], steps[0]) and unplaced (entries[2]).
    Guid[] restored = [entries[0], entries[2], steps[0]];
    await _applyMigrationAsync(h.Consumer, "MigrationReversals.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.down.sql");
    await _applyMigrationAsync(h.Consumer, "MigrationReversals.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.down.sql");
    foreach (var stream in restored) {
      await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));
    }
    await _applyMigrationAsync(h.Consumer, "Migrations.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.sql");
    await _applyMigrationAsync(h.Consumer, "Migrations.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.sql");

    // The fill gives the restored events their positions.
    Guid[] held = [.. restored.SelectMany(s => events[s])];
    var heldAt = await _originPositionsAsync(h, held);
    foreach (var id in held) {
      await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_event_store SET origin_commit_sequence = @p WHERE event_id = @e",
        ("p", heldAt[id]), ("e", id));
    }

    await _upgradeDigestRepairsAsync(h);
  }

  /// <summary>The consumer's upgrade to the release that repairs: the migrations applied to a store that never ran them.</summary>
  private static async Task _upgradeDigestRepairsAsync(TwoServiceHarness h) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      DELETE FROM wh_settings WHERE setting_key IN
        ('doubled_digest_scan_version', 'doubled_digest_scan_cursor', 'removed_row_check_version', 'removed_row_check_cursor')
      """);
    foreach (var migration in DigestRepairUpgrade) {
      await _applyMigrationAsync(h.Consumer, $"Migrations.{migration}.sql");
    }
  }

  private static async Task<Dictionary<Guid, long>> _originPositionsAsync(TwoServiceHarness h, Guid[] ids) {
    await using var conn = new NpgsqlConnection(h.Origin.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT event_id, commit_sequence FROM wh_event_store WHERE event_id = ANY(@e)", conn);
    cmd.Parameters.AddWithValue("e", ids);
    var positions = new Dictionary<Guid, long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      positions[reader.GetGuid(0)] = reader.GetInt64(1);
    }
    return positions;
  }

  private static async Task _applyMigrationAsync(TwoServiceStore store, string resource) {
    var script = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      $"Whizbang.Data.Postgres.{resource}") ?? throw new InvalidOperationException($"{resource} is not embedded");
    using var reader = new StreamReader(script);
    await TwoServiceHarness.ExecuteAsync(store, MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
  }

  /// <summary>
  /// Era "received without an origin" (before migration 325, #2008): the consumer holds received events with no origin and
  /// no origin position, their first hop naming the service that wrote them, as a release before origins were recorded
  /// stored them; their stream buckets are refolded into the local lane, where that release folded them.
  /// </summary>
  public static async Task StripOriginsAsReceivedBeforeOriginsWereKeptAsync(TwoServiceHarness h, IReadOnlyList<Guid> events) {
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', @writer::text))))
      WHERE event_id = ANY(@e);
      UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = ANY(@e);
      """, ("e", events.ToArray()), ("writer", TwoServiceHarness.ORIGIN_NAME));
    await _refoldStreamsOfAsync(h.Consumer, events);
  }

  /// <summary>
  /// Era "written here, stored under another origin" (before migration 594, #2573), on the writer's side: the consumer
  /// writes an event of its own and its store records it under the origin, as that release did, refolded by lane.
  /// Returns the event.
  /// </summary>
  public static async Task<Guid> RecordOwnEventUnderAnotherOriginAsync(TwoServiceHarness h, Guid stream) {
    var id = (await h.EmitOnConsumerAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 99))))[0];
    // Its first hop names the consumer, as every envelope a service writes does: that is how the event is known as its own.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', @writer::text))))
      WHERE event_id = @e
      """, ("e", id), ("writer", TwoServiceHarness.CONSUMER_NAME));
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = NULL WHERE event_id = @e", ("o", h.OriginId), ("e", id));
    await _refoldStreamsOfAsync(h.Consumer, [id]);
    return id;
  }

  /// <summary>Refolds the stream buckets of the events' streams from what the store now holds, every lane together.</summary>
  private static Task _refoldStreamsOfAsync(TwoServiceStore store, IReadOnlyList<Guid> events) =>
    TwoServiceHarness.ExecuteAsync(store, """
      DELETE FROM wh_stream_digests d USING wh_event_store e WHERE e.event_id = ANY(@e) AND d.stream_id = e.stream_id;
      SELECT _wh_fold_stream_digests(
        array_agg(COALESCE(s.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
        array_agg(COALESCE(s.scope ->> 't', '')), array_agg(s.event_type), array_agg(s.stream_id), array_agg(s.event_id), 'fold', NOW())
      FROM wh_event_store s WHERE s.stream_id IN (SELECT stream_id FROM wh_event_store WHERE event_id = ANY(@e));
      """, ("e", events.ToArray()));

  /// <summary>
  /// Era "superseding places before migration 461": the origin writes a superseding (latest-wins) event under a key and
  /// the consumer receives it with its flag and key, then the place a later release records for the key is taken away, as
  /// a store before 461 kept none. Returns the event.
  /// </summary>
  public static async Task<Guid> HoldASupersedingEventWithoutItsPlaceAsync(TwoServiceHarness h, Guid stream) {
    var id = (await h.EmitAsync(new TwoServiceEmit(stream, ConvergenceEmit.TypeOf<EntryAppended>(), TwoServiceHarness.FLAG_SUPERSEDING,
      "slot-key", System.Text.Json.JsonSerializer.Serialize(new EntryAppended(stream, 50)))))[0];
    _ = await h.DeliverAsync([id], withStreamVersion: true);
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET supersede_slot_at = NULL, supersede_slot_type = NULL WHERE event_id = @e", ("e", id));
    return id;
  }

  /// <summary>
  /// Era "ephemeral history before its declaration" (#2206): the origin writes presence pings as ordinary durable events and
  /// the consumer receives them, before either declares the type ephemeral. The pair must run with the type declared
  /// (<see cref="ConvergencePair.CreateAsync"/>, <c>declaredEphemeral</c>). Returns the events.
  /// </summary>
  public static async Task<Guid[]> StorePresenceBeforeItWasDeclaredEphemeralAsync(TwoServiceHarness h, Guid stream) {
    var ids = await h.EmitAsync([.. Enumerable.Range(1, 2).Select(n => ConvergenceEmit.Of(stream, new PresenceNoted(stream, n)))]);
    _ = await h.DeliverAsync(ids, withStreamVersion: true);
    return ids;
  }

  /// <summary>
  /// Era "superseding history before its declaration" (#2110): events of a type the engine's registry declares superseding
  /// (<see cref="ItemSettingChanged"/>, a contract of the origin's owned domain, so the audit compares it), stored with no
  /// superseding flag and no key, as before the type was declared, on the origin and the consumer alike. History stored
  /// before a declaration is old, so the store is filled two epochs past it and the first closure seals its epoch before the
  /// declaring release's reconcile stamps it (#3236). One entry of that epoch has not reached the consumer yet: a repair of
  /// it that lands after the stamp refolds the consumer's sealed epoch from its rows. Returns the history's events.
  /// </summary>
  public static async Task<Guid[]> StoreSupersedingHistoryBeforeItsDeclarationAsync(TwoServiceHarness h, Guid stream) {
    var ids = await h.EmitAsync([.. Enumerable.Range(1, 2).Select(n => ConvergenceEmit.Of(stream, new ItemSettingChanged {
      ItemId = stream, Name = "setting-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), Value = "value-a" }))]);
    var fillers = TrackedGuid.New().Value;
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    _ = await h.EmitAsync(filler(0));   // the entry still in flight to the consumer
    var width = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT setting_value::bigint FROM wh_settings WHERE setting_key = 'integrity_epoch_width'");
    var filled = new List<Guid>();
    await FillToAsync(h, ((await OriginHeadAsync(h) / width) + 2) * width, n => filler(n + 1), filled);
    _ = await h.DeliverAsync([.. ids, .. filled], withStreamVersion: true);
    return ids;
  }
}
