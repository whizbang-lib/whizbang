// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The erasure cascade's work in a service's own Postgres database (#2980), shared by both drivers: the stream locator over
/// the event store's subject index, the ledger (the cursor into the key store's erasure feed, the claim and the audit
/// tombstones, migration 1176, each naming why its erasure ran, migration 1306), and the row-level steps on perspective
/// tables and snapshots; and an eager re-encryption's documents and audit (#3089, migration 1310), found the same way.
/// </summary>
/// <remarks>
/// The claim is a row lock on the cursor (<c>FOR UPDATE SKIP LOCKED</c>) held by an open transaction: exactly one
/// instance holds it, a second instance is answered at once, and it ends with the holder's connection, so it can never
/// outlive a crashed instance or need renewing. The tombstone and the cursor's move commit in that same transaction.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
/// <param name="timeProvider">The clock a tombstone is dated on; the system clock when <see langword="null"/>.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/SupersededMarkerProtectionTests.cs:ReadEvents_OfASubjectWithAConvertedCopy_ReturnsTheWholeCopy_AndPassesOverTheMarkerAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only identifiers are formatted in: the schema prefix, quoted, and perspective table names read from the generated registry and checked as bare identifiers. Every value is a bound parameter.")]
public sealed class PostgresSubjectErasureStore(
    Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema = null, TimeProvider? timeProvider = null)
  : ISubjectErasureLedger, ISubjectErasureRows, ISubjectKeyReencryptionStore {
  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));
  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(subjects);
    if (subjects.Count == 0) {
      return [];
    }
    // && on the partial GIN index idx_event_store_subject_ids (932); the IS NOT NULL matches its predicate.
    return await _guidsAsync(
      $"SELECT DISTINCT stream_id FROM {_prefix}wh_event_store WHERE subject_ids IS NOT NULL AND subject_ids && $1 ORDER BY stream_id",
      [_uuids(subjects)], cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<long> GetCursorAsync(CancellationToken cancellationToken = default) {
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT sequence FROM {_prefix}wh_subject_erasure_cursor WHERE id", connection);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async ValueTask<ISubjectErasureClaim?> TryClaimAsync(CancellationToken cancellationToken = default) {
    var connection = await _open(cancellationToken).ConfigureAwait(false);
    NpgsqlTransaction? transaction = null;
    try {
      transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT sequence FROM {_prefix}wh_subject_erasure_cursor WHERE id FOR UPDATE SKIP LOCKED", connection, transaction);
      if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long cursor) {
        return new Claim(connection, transaction, cursor, _prefix, _time);
      }
    } catch {
      await _closeAsync(connection, transaction).ConfigureAwait(false);
      throw;
    }
    await _closeAsync(connection, transaction).ConfigureAwait(false);
    return null;
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(
      string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid>? subjects, CancellationToken cancellationToken = default) =>
    subjects is null
      ? await _guidsAsync($"SELECT id FROM {_table(table)} WHERE id = ANY($1) ORDER BY id", [_uuids(streams)], cancellationToken)
        .ConfigureAwait(false)
      // && on the row's subject_ids GIN index (PerspectiveSubjectIdsStartupStep); IS NOT NULL matches its predicate.
      : await _guidsAsync(
        $"SELECT id FROM {_table(table)} WHERE id = ANY($1) OR (subject_ids IS NOT NULL AND subject_ids && $2) ORDER BY id",
        [_uuids(streams), _uuids(subjects)], cancellationToken).ConfigureAwait(false);

  /// <inheritdoc />
  public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) =>
    _executeAsync($"DELETE FROM {_table(table)} WHERE id = ANY($1)", [_uuids(rows)], cancellationToken);

  /// <inheritdoc />
  public ValueTask<int> ClearIndexHashesAsync(
      string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(keys);
    // A sealed document member names its key ("sub", "cls", "pur") beside its hash ("h"): every top-level member whose
    // key is erased loses the hash, so no lookup can match the erased value; the sealed value stays, unreadable.
    const string ERASED = """
      jsonb_typeof(e.value) = 'object' AND e.value ? 'h' AND e.value ? 'sub'
      AND EXISTS (SELECT 1 FROM unnest($2::uuid[], $3::text[], $4::text[]) AS k(subject_id, data_class, purpose)
        WHERE (e.value->>'sub')::uuid = k.subject_id AND e.value->>'cls' = k.data_class
          AND COALESCE(e.value->>'pur', '') = k.purpose)
      """;
    return _executeAsync($"""
      UPDATE {_table(table)} t
      SET data = (SELECT jsonb_object_agg(e.key, CASE WHEN {ERASED} THEN e.value - 'h' ELSE e.value END) FROM jsonb_each(t.data) e)
      WHERE t.id = ANY($1) AND EXISTS (SELECT 1 FROM jsonb_each(t.data) e WHERE {ERASED})
      """,
      [_uuids(rows), _uuids([.. keys.Select(static k => k.Subject)]), _texts([.. keys.Select(static k => k.DataClass)]),
        _texts([.. keys.Select(static k => k.Purpose ?? string.Empty)])],
      cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask<int> RedactRowsAsync(
      string table, IReadOnlyCollection<Guid> rows, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(redactions);
    // The version moves, so a write prepared from the row before the redaction is refused rather than restoring it.
    // A subject id kept in a column of its own (a split physical field) is matched there.
    return _redactAsync(
      r => $"UPDATE {_table(table)} t SET data = t.data - $1, version = t.version + 1 WHERE t.id = ANY($2) AND "
        + _erased("t.data", r.SubjectColumn is { } column ? $"t.{PgIdentifier.Quote(column)}::text" : "t.data->>$6::text")
        + " RETURNING t.id::text",
      _uuids(rows), redactions, cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask<int> RedactSnapshotsAsync(
      string perspectiveName, IReadOnlyCollection<Guid> streams, IReadOnlyList<ProtectedMemberRedaction> redactions,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(redactions);
    // A snapshot stores the model under "$payload"; one taken by an earlier release may store it at the top.
    const string MODEL = "COALESCE(snapshot_data->'$payload', snapshot_data)";
    var sql = $"UPDATE {_prefix}wh_perspective_snapshots SET snapshot_data = CASE WHEN snapshot_data ? '$payload' "
      + "THEN jsonb_set(snapshot_data, ARRAY['$payload'], (snapshot_data->'$payload') - $1) ELSE snapshot_data - $1 END "
      + $"WHERE stream_id = ANY($2) AND perspective_name = $7 AND {_erased(MODEL, $"{MODEL}->>$6::text")} "
      + "RETURNING stream_id::text || ':' || snapshot_event_id::text";
    return _redactAsync(_ => sql, _uuids(streams), redactions, cancellationToken, perspectiveName);
  }

  // A member of the document is the erased subject's when it is sealed under an erased key of its class and purpose
  // (its envelope names the key), or when it is plaintext and the model's subject id member names an erased subject.
  // $1 the member, $3 the subjects (text), $4 the class, $5 the purpose ('' for none), $6 the subject id member's name;
  // <paramref name="subject"/> reads the subject id, from the document or from its column.
  private static string _erased(string document, string subject) => $"""
    ((jsonb_typeof({document}->$1) = 'object' AND {document}->$1 ? 'ct'
        AND lower({document}->$1->>'sub') = ANY($3) AND {document}->$1->>'cls' = $4 AND COALESCE({document}->$1->>'pur', '') = $5)
      OR ($6::text IS NOT NULL AND {document} ? $1 AND NOT (jsonb_typeof({document}->$1) = 'object' AND {document}->$1 ? 'ct')
        AND lower({subject}) = ANY($3)))
    """;

  // One statement per member, on one connection; a row or snapshot changed for several members counts once.
  private async ValueTask<int> _redactAsync(
      Func<ProtectedMemberRedaction, string> sqlFor, NpgsqlParameter ids, IReadOnlyList<ProtectedMemberRedaction> redactions,
      CancellationToken cancellationToken, string? perspectiveName = null) {
    var changed = new HashSet<string>(StringComparer.Ordinal);
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    foreach (var redaction in redactions) {
      await using var command = new WhizbangNpgsqlCommand(sqlFor(redaction), connection);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = redaction.JsonName });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = ids.NpgsqlDbType, Value = ids.Value });
      command.Parameters.Add(_texts([.. redaction.Subjects.Select(static s => s.ToString("D"))]));
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = redaction.DataClass });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = redaction.Purpose ?? string.Empty });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)redaction.SubjectJsonName ?? DBNull.Value });
      if (perspectiveName is not null) {
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = perspectiveName });
      }
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        changed.Add(reader.GetString(0));
      }
    }
    return changed.Count;
  }

  private const string EVENTS = "wh_event_store";

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SealedDocument>> ReadEventsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(subjects);
    // && on the partial GIN index idx_event_store_subject_ids (932), as the locator reads it; the body is the event's.
    // #2435: a copy that gave up its body to a newer copy of its key holds nothing to re-seal, and is left out; the newest
    // whole copy of its key carries the content, and is read here as itself.
    return await _documentsAsync(
      $"SELECT es.event_id, NULL::uuid, eb.event_data::text FROM {_prefix}wh_event_store es "
      + $"JOIN {_prefix}wh_event_body eb ON eb.event_id = es.event_id "
      + "WHERE es.subject_ids IS NOT NULL AND es.subject_ids && $1 AND eb.event_data IS NOT NULL",
      [_uuids(subjects)], SealedDocumentKind.Event, EVENTS, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SealedDocument>> ReadRowsAsync(
      string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streams);
    ArgumentNullException.ThrowIfNull(subjects);
    // The rows the erasure cascade would find: keyed by a located stream, or naming a subject in their own subject index.
    return await _documentsAsync(
      $"SELECT id, NULL::uuid, data::text FROM {_table(table)} WHERE id = ANY($1) OR (subject_ids IS NOT NULL AND subject_ids && $2)",
      [_uuids(streams), _uuids(subjects)], SealedDocumentKind.Row, table, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SealedDocument>> ReadSnapshotsAsync(
      string perspectiveName, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streams);
    return await _documentsAsync(
      $"SELECT stream_id, snapshot_event_id, snapshot_data::text FROM {_prefix}wh_perspective_snapshots "
      + "WHERE stream_id = ANY($1) AND perspective_name = $2",
      [_uuids(streams), new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = perspectiveName }],
      SealedDocumentKind.Snapshot, perspectiveName, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>
  /// An event's body is rewritten in place: its row in <c>wh_event_store</c> (id, stream, version, position, subjects) is not
  /// touched, and stream digests hash identities, not payloads, so no digest changes. A row keeps its version: its values
  /// read the same. Each replace compares the stored JSON with what was read, so a concurrent write is never overwritten.
  /// </remarks>
  public async ValueTask<bool> ReplaceAsync(SealedDocument document, string json, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(document);
    ArgumentNullException.ThrowIfNull(json);
    var id = document.Id;
    var (sql, extra) = id.Kind switch {
      SealedDocumentKind.Event => ($"UPDATE {_prefix}wh_event_body SET event_data = $2::jsonb WHERE event_id = $1 AND event_data = $3::jsonb",
        (NpgsqlParameter?)null),
      SealedDocumentKind.Row => ($"UPDATE {_table(id.Container)} SET data = $2::jsonb WHERE id = $1 AND data = $3::jsonb", null),
      _ => ($"UPDATE {_prefix}wh_perspective_snapshots SET snapshot_data = $2::jsonb "
        + "WHERE stream_id = $1 AND snapshot_data = $3::jsonb AND perspective_name = $4 AND snapshot_event_id = $5",
        new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = id.Container }),
    };
    List<NpgsqlParameter> parameters = [
      new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id.Id },
      new() { NpgsqlDbType = NpgsqlDbType.Text, Value = json },
      new() { NpgsqlDbType = NpgsqlDbType.Text, Value = document.Json },
    ];
    if (extra is not null) {
      parameters.Add(extra);
      parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id.SnapshotEventId!.Value });
    }
    return await _executeAsync(sql, [.. parameters], cancellationToken).ConfigureAwait(false) == 1;
  }

  /// <inheritdoc />
  public async ValueTask RecordAsync(SubjectKeyReencryptionRecord record, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(record);
    // No personal data: how many subjects the selector named (never which), the class and purpose labels, the counts.
    await _executeAsync($"""
      INSERT INTO {_prefix}wh_subject_key_reencryptions
        (run_id, selector_subject_count, selector_classes, selector_purposes, keys_reencrypted, events_reencrypted, rows_reencrypted,
         snapshots_reencrypted, values_unreadable, keys_erased, versions_retired, started_at, completed_at)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
      """, [
      new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = record.RunId },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)record.SubjectCount ?? DBNull.Value },
      new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)record.Classes?.ToArray() ?? DBNull.Value },
      new() {
        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
        Value = (object?)record.Purposes?.Select(static p => p ?? string.Empty).ToArray() ?? DBNull.Value,
      },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Keys },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Events },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Rows },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Snapshots },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Unreadable },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.Erased },
      new() { NpgsqlDbType = NpgsqlDbType.Integer, Value = record.VersionsRetired },
      new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = record.StartedAt.UtcDateTime },
      new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = record.CompletedAt.UtcDateTime },
    ], cancellationToken).ConfigureAwait(false);
  }

  // Each document a query reads: its id, a snapshot's event (NULL otherwise) and its JSON.
  private async ValueTask<IReadOnlyList<SealedDocument>> _documentsAsync(string sql, NpgsqlParameter[] parameters, SealedDocumentKind kind,
      string container, CancellationToken cancellationToken) {
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    command.Parameters.AddRange(parameters);
    List<SealedDocument> documents = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      documents.Add(new SealedDocument(
        new SealedDocumentId(kind, container, reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)), reader.GetString(2)));
    }
    return documents;
  }

  private string _table(string table) => _prefix + PgIdentifier.RequireBare(table, nameof(table));

  private async ValueTask<IReadOnlyList<Guid>> _guidsAsync(string sql, NpgsqlParameter[] parameters, CancellationToken cancellationToken) {
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    command.Parameters.AddRange(parameters);
    List<Guid> ids = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private async ValueTask<int> _executeAsync(string sql, NpgsqlParameter[] parameters, CancellationToken cancellationToken) {
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    command.Parameters.AddRange(parameters);
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static NpgsqlParameter _uuids(IReadOnlyCollection<Guid> values) =>
    new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = values.ToArray() };

  private static NpgsqlParameter _texts(string[] values) =>
    new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = values };

  private static async ValueTask _closeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction) {
    if (transaction is not null) {
      await transaction.DisposeAsync().ConfigureAwait(false);
    }
    await connection.DisposeAsync().ConfigureAwait(false);
  }

  /// <summary>The claim: the open transaction holding the cursor row.</summary>
  private sealed class Claim(NpgsqlConnection connection, NpgsqlTransaction transaction, long cursor, string prefix, TimeProvider time)
    : ISubjectErasureClaim {
    public long Cursor { get; } = cursor;

    public async ValueTask CompleteAsync(SubjectErasure erasure, SubjectErasureOutcome outcome, CancellationToken cancellationToken = default) {
      ArgumentNullException.ThrowIfNull(erasure);
      ArgumentNullException.ThrowIfNull(outcome);
      var cascadedAt = time.GetUtcNow();
      // The tombstone records no personal data: how many subjects the selector named (never which), the classes and
      // purposes (labels, not data), the counts and the times.
      await using (var tombstone = new WhizbangNpgsqlCommand($"""
        INSERT INTO {prefix}wh_subject_erasure_tombstones
          (sequence, selector_subject_count, selector_classes, selector_purposes, keys_removed, subjects_removed,
           streams_located, streams_rebuilt, rows_purged, rows_redacted, hashes_cleared, snapshots_redacted, erased_at, cascaded_at,
           origin)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
        ON CONFLICT (sequence) DO NOTHING
        """, connection, transaction)) {
        var selector = erasure.Selector;
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = erasure.Sequence });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)selector.Subjects?.Count ?? DBNull.Value });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)selector.Classes?.ToArray() ?? DBNull.Value });
        tombstone.Parameters.Add(new NpgsqlParameter {
          NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
          Value = (object?)selector.Purposes?.Select(static p => p ?? string.Empty).ToArray() ?? DBNull.Value,
        });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = erasure.Removed.Count });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = erasure.Removed.Select(static k => k.Subject).Distinct().Count() });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.StreamsLocated });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.StreamsRebuilt });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.RowsPurged });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.RowsRedacted });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.HashesCleared });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = outcome.SnapshotsRedacted });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = erasure.ErasedAt.UtcDateTime });
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = cascadedAt.UtcDateTime });
        // #3009 (migration 1306): why the erasure ran, as the feed recorded it.
        tombstone.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = SubjectErasureOrigins.NameOf(selector.Origin) });
        await tombstone.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
      await using (var advance = new WhizbangNpgsqlCommand(
          $"UPDATE {prefix}wh_subject_erasure_cursor SET sequence = GREATEST(sequence, $1), updated_at = NOW() WHERE id",
          connection, transaction)) {
        advance.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = erasure.Sequence });
        await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _closeAsync(connection, transaction);
  }
}
