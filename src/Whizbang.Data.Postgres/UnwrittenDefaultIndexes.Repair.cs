// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

internal static partial class UnwrittenDefaultIndexes {
  /// <summary>
  /// The indexes owed a repair: those that hold blank entries, and those that may and cannot be judged by reading them. A
  /// sound one is remembered, so it is read once per rewrite; the record of an index that is gone is removed.
  /// </summary>
  /// <param name="conn">An open connection, outside any transaction.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One entry per index owed a repair, the damaged ones first.</returns>
  internal static async Task<IReadOnlyList<DamagedIndex>> FindAsync(DbConnection conn, string prefix, CancellationToken cancellationToken) {
    await using (var forget = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand())) {
      forget.CommandText = $"DELETE FROM {prefix}wh_index_checks k WHERE to_regclass(@prefix || quote_ident(k.index_name)) IS NULL";
      forget.Parameters.Add(new NpgsqlParameter(nameof(prefix), prefix));
      await forget.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    var found = new List<DamagedIndex>();
    foreach (var suspect in await _suspectsAsync(conn, prefix, null, null, cancellationToken).ConfigureAwait(false)) {
      var entries = await _blankEntriesAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false);
      if (entries == 0) {
        await _recordSoundAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false);
        continue;
      }
      found.Add(new DamagedIndex(suspect.Table, suspect.Index) {
        BlankEntries = entries,
        DuplicateKeys = await _duplicateKeysAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false),
        KeyedByStream = suspect.KeyedByStream,
      });
    }
    return [.. found.OrderBy(d => d.BlankEntries is null).ThenBy(d => d.TableName, StringComparer.Ordinal).ThenBy(d => d.IndexName, StringComparer.Ordinal)];
  }

  /// <summary>
  /// Rebuilds the index with <c>REINDEX CONCURRENTLY</c>, once no two rows hold the same key; leaves it as it is otherwise,
  /// or when it is no longer owed a repair.
  /// </summary>
  /// <param name="conn">An open connection as the table's owner, outside any transaction.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="index">The index, as <see cref="FindAsync"/> reported it.</param>
  /// <param name="lockTimeout">The longest the rebuild waits for any one lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the rebuild did; no size when it did not run.</returns>
  internal static async Task<QueueIndexRebuild> RebuildAsync(
      DbConnection conn, string prefix, DamagedIndex index, TimeSpan lockTimeout, CancellationToken cancellationToken) =>
    await _suspectAsync(conn, prefix, index, cancellationToken).ConfigureAwait(false) is { } suspect
      ? await _rebuildAsync(conn, prefix, suspect, lockTimeout, cancellationToken).ConfigureAwait(false)
      : new QueueIndexRebuild(null);

  /// <summary>The streams that hold two rows under one key of the index, after <paramref name="after"/>, in id order.</summary>
  /// <param name="conn">An open connection, outside any transaction.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="index">An index keyed by the stream (<see cref="DamagedIndex.KeyedByStream"/>).</param>
  /// <param name="after">The last stream already taken; the empty id starts from the first.</param>
  /// <param name="limit">The most streams to return.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  internal static async Task<IReadOnlyList<Guid>> DuplicatedStreamsAsync(
      DbConnection conn, string prefix, DamagedIndex index, Guid after, int limit, CancellationToken cancellationToken) {
    if (await _suspectAsync(conn, prefix, index, cancellationToken).ConfigureAwait(false) is not { KeyedByStream: true } suspect) {
      return [];
    }
    await using var transaction = await _readingTheTableAsync(conn, cancellationToken).ConfigureAwait(false);
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = $"SELECT DISTINCT d.id FROM ({_duplicates(prefix, suspect, "min(id::TEXT)::UUID AS id")}) d WHERE d.id > @after ORDER BY d.id LIMIT @limit";
    cmd.CommandTimeout = 0;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(after), after));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(limit), limit));
    var streams = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      streams.Add(reader.GetGuid(0));
    }
    return streams;
  }

  /// <summary>
  /// Leaves one row for each key of the stream in the index: the one written last, which is the one a rebuild of the stream
  /// just wrote. Call only once the stream has been rebuilt from its events.
  /// </summary>
  /// <param name="conn">An open connection, outside any transaction.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="index">An index keyed by the stream (<see cref="DamagedIndex.KeyedByStream"/>).</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows removed.</returns>
  internal static async Task<int> RemoveOlderDuplicatesAsync(
      DbConnection conn, string prefix, DamagedIndex index, Guid streamId, CancellationToken cancellationToken) {
    if (await _suspectAsync(conn, prefix, index, cancellationToken).ConfigureAwait(false) is not { KeyedByStream: true } suspect) {
      return 0;
    }
    await using var transaction = await _readingTheTableAsync(conn, cancellationToken).ConfigureAwait(false);
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    var table = prefix + PgIdentifier.Quote(suspect.Table);
    cmd.CommandText = $"""
      DELETE FROM {table} WHERE ctid IN (
        SELECT r.at FROM (
          SELECT ctid AS at, row_number() OVER (PARTITION BY {_keys(suspect)} ORDER BY age(xmin), ctid DESC) AS nth
            FROM {table} WHERE id = @id{_and(suspect)}) r
         WHERE r.nth > 1)
      """;
    cmd.Parameters.Add(new NpgsqlParameter("id", streamId));
    var removed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return removed;
  }

  private static async Task<Suspect?> _suspectAsync(
      DbConnection conn, string prefix, DamagedIndex index, CancellationToken cancellationToken) =>
    (await _suspectsAsync(conn, prefix, index.TableName, index.IndexName, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
}
