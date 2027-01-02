// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>What the store holds for an event's body, and what a read returns for it (#2435).</summary>
/// <param name="Stored">What the store holds.</param>
/// <param name="Body">What <see cref="EventBodyResolver"/> resolved it to.</param>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
public sealed record LocatedEventBody(StoredEventBody Stored, ResolvedEventBody Body);

/// <summary>
/// Reads what the store holds for the bodies of events a read returned without one (#2435), the same way for both
/// Postgres drivers and for every read path, and hands each to <see cref="EventBodyResolver"/>: the one statement under
/// the event store reads, the perspective drain, the events-by-id read and the redelivery selection.
/// </summary>
/// <remarks>
/// <para>
/// A read joins the body row as it always did, so an inline event costs nothing more. Only the events whose row came back
/// with no body are asked about here, in one statement for the batch, and a batch that has none runs no statement.
/// </para>
/// <para>
/// A Superseded locator is read as the newest copy of its key, in its lane, that is still stored whole
/// (<c>_wh_supersedes</c> decides newer), found once for each key of the batch through the key's index and judged by the
/// envelope flag alone, so a key with many converted copies is walked once a batch, never once a marker. The locator's own
/// target is the copy that replaced it when it was converted; that copy may itself have been converted since.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersededMarkerReadTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by the caller's identifier helper; the ids are a bound parameter.")]
public static partial class EventBodyLocatorSql {
  /// <summary>The statement: one row for each of the ids the store holds.</summary>
  /// <param name="prefix">The schema prefix, with its dot, or empty.</param>
  /// <returns>The statement, with the ids as <c>@ids</c>.</returns>
  internal static string Select(string prefix) => $"""
    WITH asked AS (
      SELECT es.event_id, es.event_type, COALESCE(es.flags, 0) AS flags, es.stream_id,
             COALESCE(es.supersede_group, es.event_type) AS grp, es.supersede_key, es.origin_service_id,
             eb.event_data::text AS event_data, eb.locator_kind
      FROM {prefix}wh_event_store es
      LEFT JOIN {prefix}wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.event_id = ANY(@ids)
    ),
    keys AS (
      SELECT DISTINCT a.stream_id, a.grp, a.supersede_key, a.origin_service_id
      FROM asked a
      WHERE a.locator_kind = {(short)EventBodyLocatorKind.Superseded} AND a.supersede_key IS NOT NULL
    ),
    heads AS (
      SELECT k.stream_id, k.grp, k.supersede_key, k.origin_service_id, h.event_id, h.event_type
      FROM keys k
      CROSS JOIN LATERAL (
        SELECT n.event_id, n.event_type
        FROM {prefix}wh_event_store n
        WHERE n.stream_id = k.stream_id
          AND COALESCE(n.supersede_group, n.event_type) = k.grp
          AND n.supersede_key = k.supersede_key
          AND n.origin_service_id IS NOT DISTINCT FROM k.origin_service_id
          AND COALESCE(n.flags, 0) & {(int)EventFlags.BodyNotInline} = 0
          AND NOT EXISTS (
            SELECT 1 FROM {prefix}wh_event_store m
            WHERE m.stream_id = n.stream_id
              AND COALESCE(m.supersede_group, m.event_type) = k.grp
              AND m.supersede_key = n.supersede_key
              AND m.origin_service_id IS NOT DISTINCT FROM n.origin_service_id
              AND COALESCE(m.flags, 0) & {(int)EventFlags.BodyNotInline} = 0
              AND {prefix}_wh_supersedes(m.origin_service_id, m.origin_commit_sequence, m.version,
                                         n.origin_service_id, n.origin_commit_sequence, n.version))
        LIMIT 1
      ) h
    )
    SELECT a.event_id, a.event_type, a.flags, a.event_data, a.locator_kind, h.event_id, h.event_type, hb.event_data::text
    FROM asked a
    LEFT JOIN heads h
      ON h.stream_id = a.stream_id AND h.grp = a.grp AND h.supersede_key = a.supersede_key
     AND h.origin_service_id IS NOT DISTINCT FROM a.origin_service_id
     AND a.locator_kind = {(short)EventBodyLocatorKind.Superseded}
    LEFT JOIN {prefix}wh_event_body hb ON hb.event_id = h.event_id
    """;

  /// <summary>What the store holds for the body of each of <paramref name="eventIds"/>; an id it does not hold is left out.</summary>
  /// <param name="command">A command on the read's connection (and in its transaction, when it has one); its text and
  /// parameters are set here.</param>
  /// <param name="prefix">The schema prefix, with its dot, or empty.</param>
  /// <param name="eventIds">The events a read returned without a body.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each event's stored body, by event id.</returns>
  public static async Task<Dictionary<Guid, StoredEventBody>> FetchAsync(
      DbCommand command, string prefix, IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(eventIds);
    var stored = new Dictionary<Guid, StoredEventBody>(eventIds.Count);
    if (eventIds.Count == 0) {
      return stored;
    }
    command.CommandText = Select(prefix);
#pragma warning disable RCS1130 // NpgsqlDbType third-party enum; bitwise composition is its documented API.
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = eventIds.ToArray() });
#pragma warning restore RCS1130
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var eventId = reader.GetGuid(0);
      stored[eventId] = new StoredEventBody(
        eventId, reader.GetString(1), (EventFlags)reader.GetInt32(2),
        await _textAsync(reader, 3, cancellationToken).ConfigureAwait(false),
        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt16(4),
        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(5),
        await _textAsync(reader, 6, cancellationToken).ConfigureAwait(false),
        await _textAsync(reader, 7, cancellationToken).ConfigureAwait(false));
    }
    return stored;
  }

  /// <summary>
  /// The body each of <paramref name="eventIds"/> is read as: <see cref="FetchAsync"/>, then <see cref="EventBodyResolver"/>
  /// for each, with <paramref name="layouts"/> deciding what a marker's type does with it. A marker that can be read as
  /// nothing (no copy of its key is stored whole any more) is logged by name, since the read then passes over it.
  /// </summary>
  /// <param name="command">A command on the read's connection; see <see cref="FetchAsync"/>.</param>
  /// <param name="prefix">The schema prefix, with its dot, or empty.</param>
  /// <param name="eventIds">The events a read returned without a body.</param>
  /// <param name="layouts">This service's resolved layouts, or null to deliver every marker.</param>
  /// <param name="logger">Logs a marker that cannot be resolved.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each event's stored and resolved body, by event id. Every id asked for has an entry: one the store does not
  /// hold (its event was removed after the read) is there with no body, which a read passes over.</returns>
  /// <exception cref="UnknownEventBodyLocatorException">An event's locator is of a kind this release does not know.</exception>
  public static async Task<Dictionary<Guid, LocatedEventBody>> ResolveAsync(
      DbCommand command, string prefix, IReadOnlyCollection<Guid> eventIds, SupersedeLayouts? layouts, ILogger logger,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(logger);
    var stored = await FetchAsync(command, prefix, eventIds, cancellationToken).ConfigureAwait(false);
    var resolved = new Dictionary<Guid, LocatedEventBody>(stored.Count);
    Func<string, MarkerReplay>? replay = layouts is null ? null : layouts.MarkerReplayOf;
    foreach (var (eventId, body) in stored) {
      var result = EventBodyResolver.Resolve(body, replay);
      if (result.Resolution == EventBodyResolution.Unresolvable && (body.Flags & EventFlags.BodyNotInline) != 0) {
        LogUnresolvable(logger, eventId, body.EventType);
      }
      resolved[eventId] = new LocatedEventBody(body, result);
    }
    // An event removed between the read and this statement: nothing is stored for it, so it has no body to read.
    foreach (var gone in eventIds.Where(id => !resolved.ContainsKey(id))) {
      var nothing = new StoredEventBody(gone, string.Empty, EventFlags.None, null);
      resolved[gone] = new LocatedEventBody(nothing, EventBodyResolver.Resolve(nothing, replay));
    }
    return resolved;
  }

  private static async Task<string?> _textAsync(DbDataReader reader, int ordinal, CancellationToken cancellationToken) =>
    await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(ordinal);

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Event {EventId} ({EventType}) gave up its body when a newer copy of its key was stored, and no copy of that key is stored whole any more, so the read passes over it")]
  private static partial void LogUnresolvable(ILogger logger, Guid eventId, string eventType);
}
