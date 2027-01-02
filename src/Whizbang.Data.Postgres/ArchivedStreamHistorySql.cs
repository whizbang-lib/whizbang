// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The event store's version questions, which account for the archive the stream lifecycle ledger records (#1933). Shared
/// by both Postgres drivers so they ask them the same way. Parameters: <c>@StreamId</c>, and <c>@BeforeEventId</c> for
/// the history probes.
/// </summary>
/// <remarks>
/// <para>
/// Each question is one statement, so a stream that was never archived costs what it always did: one round trip. The
/// ledger is read in the same statement, by its key.
/// </para>
/// <para>
/// A stream has archived history when its ledger row is <c>Archived</c>, names an archive (<c>archive_locator</c>), or
/// records that its archive was deleted (<c>archive_deleted_at</c>). Every archive takes a stream's lowest versions, so
/// that history is older than every hot event. The ledger records that an archive exists, not the types it holds, so
/// the typed probe counts archived history for every perspective: a false "yes" costs a re-fold that reads through the
/// archive and builds the right row, while a false "no" would build the row from the new events alone.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/archive-store#version-questions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamHistoryProbeSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamHistoryProbeTests.cs</tests>
internal static class ArchivedStreamHistorySql {
  // The ledger row of a stream with archived history, read by its key.
  private static string _archivedHistory(string prefix) => $"""
    SELECT 1 FROM {prefix}wh_stream_lifecycle l
    WHERE l.stream_id = @StreamId
      AND (l.state = 'Archived' OR l.archive_locator IS NOT NULL OR l.archive_deleted_at IS NOT NULL)
    """;

  /// <summary>
  /// The stream's last version: its newest hot version, else the last version its ledger row records (a stream archived
  /// whole keeps it on its tombstone, and so does one that started a new generation, #1734), else -1. The ledger lookup is
  /// the second argument of the <c>COALESCE</c>, so it runs only when nothing is hot.
  /// </summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement; one <c>bigint</c> column.</returns>
  internal static string LastSequence(string prefix) => $"""
    SELECT COALESCE(
      (SELECT MAX(e.version) FROM {prefix}wh_event_store e WHERE e.stream_id = @StreamId),
      (SELECT l.last_version FROM {prefix}wh_stream_lifecycle l WHERE l.stream_id = @StreamId),
      -1)
    """;

  /// <summary>
  /// #2801: a hot event before <paramref name="before"/>'s place in the stream: at a lower version than that event's when
  /// the stream holds it, never by id (ids derived inside one cascade sort by a hash). An event the stream does not hold
  /// has no place in it, and is compared by id as it always was.
  /// </summary>
  /// <param name="prefix">The schema prefix.</param>
  /// <param name="stream">The stream's column or parameter.</param>
  /// <param name="before">The event's column or parameter.</param>
  /// <returns>The predicate over <c>e</c>.</returns>
  private static string _before(string prefix, string stream, string before) =>
    $"COALESCE(e.version < (SELECT a.version FROM {prefix}wh_event_store a WHERE a.stream_id = {stream} AND a.event_id = {before}), "
    + $"e.event_id < {before})";

  /// <summary>
  /// #3193: the commit sequence of <c>@EventId</c> wherever the event lives: the hot store's (null while it is not stamped
  /// yet), else the one the table archive kept, else the one an object archive's position index kept (#2701). A replay
  /// that starts after an archived event reads where it starts here; read as unstamped, it would leave out every stamped
  /// collective after it (#3154). Null for an event the store never held. Each lookup is a probe by the event id, and the
  /// archives are read only for an event the hot store does not hold.
  /// </summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement; one nullable <c>bigint</c> column.</returns>
  internal static string CommitSequenceOf(string prefix) => $"""
    SELECT CASE
             WHEN h.held THEN h.commit_sequence
             ELSE COALESCE(
               (SELECT a.commit_sequence FROM {prefix}wh_event_archive a WHERE a.event_id = @EventId),
               (SELECT p.commit_sequence FROM {prefix}wh_archived_event_positions p WHERE p.event_id = @EventId))
           END
    FROM (SELECT count(*) > 0 AS held, max(e.commit_sequence) AS commit_sequence
          FROM {prefix}wh_event_store e WHERE e.event_id = @EventId) h
    """;

  /// <summary>Whether the stream holds a hot event ordered before <c>@BeforeEventId</c>, or has archived history.</summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement; one <c>boolean</c> column.</returns>
  internal static string HasEventsBefore(string prefix) => $"""
    SELECT EXISTS (SELECT 1 FROM {prefix}wh_event_store e WHERE e.stream_id = @StreamId AND {_before(prefix, "@StreamId", "@BeforeEventId")})
        OR EXISTS ({_archivedHistory(prefix)})
    """;

  /// <summary>
  /// The distinct stored types of the stream's hot events ordered before <c>@BeforeEventId</c>, plus one null row when
  /// the stream has archived history.
  /// </summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement; one nullable <c>text</c> column.</returns>
  internal static string EventTypesBefore(string prefix) => $"""
    (SELECT DISTINCT e.event_type FROM {prefix}wh_event_store e WHERE e.stream_id = @StreamId AND {_before(prefix, "@StreamId", "@BeforeEventId")})
    UNION ALL
    (SELECT NULL::text FROM ({_archivedHistory(prefix)}) archived)
    """;

  /// <summary>
  /// <see cref="EventTypesBefore"/> for many streams in one statement: each stream's distinct stored types of the hot
  /// events before its own event, plus one null-typed row for each stream with archived history. Parameters:
  /// <c>@StreamIds</c> and <c>@BeforeEventIds</c>, two <c>uuid[]</c> of one length, paired by position.
  /// </summary>
  /// <param name="prefix">The schema prefix (<see cref="PgIdentifier.QualifyPrefix"/>), empty for the search path.</param>
  /// <returns>The statement; a <c>uuid</c> stream column and a nullable <c>text</c> type column.</returns>
  internal static string EventTypesBeforeMany(string prefix) => $"""
    SELECT p.stream_id, t.event_type
    FROM unnest(@StreamIds, @BeforeEventIds) AS p(stream_id, before_id)
    CROSS JOIN LATERAL (
      SELECT DISTINCT e.event_type FROM {prefix}wh_event_store e WHERE e.stream_id = p.stream_id AND {_before(prefix, "p.stream_id", "p.before_id")}
    ) t
    UNION ALL
    SELECT l.stream_id, NULL::text FROM {prefix}wh_stream_lifecycle l
    WHERE l.stream_id = ANY(@StreamIds)
      AND (l.state = 'Archived' OR l.archive_locator IS NOT NULL OR l.archive_deleted_at IS NOT NULL)
    """;

  /// <summary>
  /// Reads the rows of <see cref="EventTypesBefore"/>: true when one is the null row of archived history, or names a
  /// type in <paramref name="eventTypes"/> (matched through <see cref="Whizbang.Core.Messaging.EventTypeMatchingHelper"/> only).
  /// </summary>
  /// <param name="storedTypes">The rows.</param>
  /// <param name="eventTypes">The types the perspective folds.</param>
  /// <returns>Whether the stream has history the perspective folds, or archived history.</returns>
  internal static bool AnyHandledOrArchived(IEnumerable<string?> storedTypes, IReadOnlyList<Type> eventTypes) {
    var lookup = global::Whizbang.Core.Messaging.EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
    foreach (var stored in storedTypes) {
      if (stored is null
          || global::Whizbang.Core.Messaging.EventTypeMatchingHelper.TryResolveType(lookup, stored, out _)
          || global::Whizbang.Core.Messaging.RepresentedMessageReader.IsRepresentedAmong(lookup, stored)) {
        return true;
      }
    }
    return false;
  }
}
