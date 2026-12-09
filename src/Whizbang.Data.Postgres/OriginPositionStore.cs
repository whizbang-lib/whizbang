// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres;

/// <summary>The next batch of missing origin positions to ask one origin for (#2544).</summary>
/// <param name="OriginServiceId">The origin the events were received from.</param>
/// <param name="EventIds">The events to ask for; empty when every row the batch read was answered unknown before.</param>
/// <param name="LapEnded">True when the walk reached the end of the origin's held rows and pauses before the next lap.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
public sealed record OriginPositionAsk(Guid OriginServiceId, IReadOnlyList<Guid> EventIds, bool LapEnded) {
  /// <summary>
  /// #2862: rows the batch read past without asking because the origin answered them unknown within the recheck interval.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public int PassedUnknown { get; init; }

  /// <summary>
  /// #2862: rows the batch read past without asking because no integrity digest counts them (an exempt type, an ephemeral
  /// event, one delivered at most once, or one excluded from integrity): their position decides nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public int PassedIneligible { get; init; }
}

/// <summary>What a position ask says about the asked events' types (#2868, #2962).</summary>
/// <param name="Renderings">The asker's renderings of the types, version and all (<see cref="RequestOriginPositions.TypeRenderings"/>); null without a catalog.</param>
/// <param name="AskedTypes">The version-free type each asked event is stored under, grouped by type (<see cref="RequestOriginPositions.AskedTypes"/>).</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
public sealed record OriginPositionAskTypes(IReadOnlyList<string>? Renderings, IReadOnlyList<AskedEventsOfType> AskedTypes);

/// <summary>What an origin answered for one asked event (#2544).</summary>
/// <param name="EventId">The event.</param>
/// <param name="State"><c>positioned</c>, <c>unstamped</c>, <c>archived</c> or <c>unknown</c>.</param>
/// <param name="CommitSequence">The origin's commit sequence when it has one.</param>
/// <param name="TenantScope">#2588: the tenant scope it is stored under (null when unscoped or not held).</param>
/// <param name="EventType">#2588: its stored type name, when the origin holds it.</param>
/// <param name="StreamId">#2588: its stream, when the origin holds it.</param>
/// <param name="SlotPlace">#2865: for a superseding event it holds, where it counts the key in its own lane.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
public sealed record OriginPositionLookup(Guid EventId, string State, long? CommitSequence, string? TenantScope = null,
  string? EventType = null, Guid? StreamId = null, long? SlotPlace = null);

/// <summary>What applying one origin's position answer did (#2544).</summary>
/// <param name="Filled">Positions filled (only ever NULL ones).</param>
/// <param name="UnknownRecorded">Events recorded as unknown to the origin, never asked again.</param>
/// <param name="StreamsReordered">Streams where the fill changed the replay order of at least one perspective's events.</param>
/// <param name="PerspectivesRewound">Perspective cursors newly flagged to replay their stream from the first version their
/// own replay order changed at; a cursor an earlier fill already flagged is not counted again.</param>
/// <param name="RewindsSkipped">Rewinds the fill's reorder asked for and did not make, because no event at or after the
/// changed version that the perspective reads still has a body: the reap deleted them past their retention, so there is
/// nothing to replay (#2591). The cursor stays where it is and keeps its snapshots.</param>
/// <param name="FirstSkippedRewind">The first skipped rewind, for the log line that reports them; null when none was.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
public sealed record OriginPositionFillResult(int Filled, int UnknownRecorded, int StreamsReordered, int PerspectivesRewound,
  int RewindsSkipped = 0, OriginPositionSkippedRewind? FirstSkippedRewind = null);

/// <summary>
/// #2818: an event its origin answered unknown at least the resolution bound's number of times: excluded from integrity by
/// rule (its stream holds the origin's copy of it), or left for an operator to exclude.
/// </summary>
/// <param name="EventId">The event.</param>
/// <param name="Excluded">True when it was excluded by rule; false when it waits for an operator.</param>
/// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
public sealed record OriginPositionUnknownResolution(Guid EventId, bool Excluded);

/// <summary>A rewind the fill asked for and skipped, because nothing at or after its trigger can be read (#2591).</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="PerspectiveName">The perspective whose cursor stays where it is.</param>
/// <param name="TriggerEventId">The event the fill's reorder named, whose body (and every later one the perspective reads)
/// was reaped.</param>
/// <docs>resilience/stream-integrity#a-rewind-never-reaches-below-the-reap-floor</docs>
public sealed record OriginPositionSkippedRewind(Guid StreamId, string PerspectiveName, Guid TriggerEventId);

/// <summary>
/// The database side of filling missing origin positions (#2544, migration 561): the receiver's walk over the events it
/// holds without a position, the origin's lookup, and the receiver's fill. Reached through
/// <see cref="PostgresArchiveConnection"/>, as the other maintenance-cycle integrity work is.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class OriginPositionStore {
  /// <summary>The longest list of event ids one answer covers; the rest of a larger request is asked again on a later lap.</summary>
  public const int MAX_EVENTS_PER_ANSWER = 10_000;

  private const string UNKNOWN = "unknown";
  private const string UNSTAMPED = "unstamped";

  /// <summary>
  /// #2868: the most events read under one composite when placing a child by its pre-#2266 id: twice a composite's default
  /// cap (<see cref="Whizbang.Core.Minting.ICompositeEvent.MaxInnerEventsAllowed"/>), so one composite's children and the
  /// events derived beside them fit.
  /// </summary>
  public const int MAX_CANDIDATES_PER_COMPOSITE = 20_000;

  /// <summary>
  /// #2962: the most events read under one asked id's composite prefix and ordinal, from the store and from the archive table
  /// each, when placing a child by its type. A read that reaches it leaves the id unknown, since a second event of the type
  /// may lie past it.
  /// </summary>
  public const int MAX_COPIES_PER_ASKED_ID = 16;

  private readonly PostgresArchiveConnection _database;
  private readonly string _prefix;

  /// <summary>Creates the store over the service's own database.</summary>
  /// <param name="database">How to reach it.</param>
  public OriginPositionStore(PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(database);
    _database = database;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Takes the next batch to ask one origin for, advancing that origin's walk (<c>wh_origin_position_ask</c>).</summary>
  /// <param name="batchSize">The most held rows the batch reads.</param>
  /// <param name="lapPause">The pause before a walk that reached the end starts over.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, or null when no origin is due.</returns>
  public Task<OriginPositionAsk?> AskAsync(int batchSize, TimeSpan lapPause, DateTimeOffset now, CancellationToken cancellationToken) =>
    AskAsync(batchSize, lapPause, unknownRecheckAfter: null, now, cancellationToken);

  /// <summary>
  /// Takes the next batch to ask one origin for, advancing that origin's walk (<c>wh_origin_position_ask</c>), and asks an
  /// event its origin answered unknown once more when the answer is at least <paramref name="unknownRecheckAfter"/> old
  /// (#2701): an origin can come to place an event it could not (one archived to an object store before the archive kept
  /// positions is indexed later). Asking again restarts the wait.
  /// </summary>
  /// <param name="batchSize">The most held rows the batch reads.</param>
  /// <param name="lapPause">The pause before a walk that reached the end starts over.</param>
  /// <param name="unknownRecheckAfter">How long an unknown answer stands before it is asked again; null never asks again.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, or null when no origin is due.</returns>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs</tests>
  public Task<OriginPositionAsk?> AskAsync(int batchSize, TimeSpan lapPause, TimeSpan? unknownRecheckAfter, DateTimeOffset now,
      CancellationToken cancellationToken) =>
    AskAsync(batchSize, batchSize, lapPause, unknownRecheckAfter, now, cancellationToken);

  /// <summary>
  /// #2862: takes the next batch to ask one origin for, advancing that origin's walk (<c>wh_origin_position_ask</c>). Only
  /// events an integrity digest counts are asked about, and not those the origin answered unknown less than
  /// <paramref name="unknownRecheckAfter"/> ago; the batch reads up to <paramref name="maxRead"/> held rows to take
  /// <paramref name="batchSize"/> it asks about, so rows it does not ask about never spend a request, and its cursor passes
  /// them.
  /// </summary>
  /// <param name="batchSize">The most events the batch asks about.</param>
  /// <param name="maxRead">The most held rows the batch reads; never fewer than <paramref name="batchSize"/>.</param>
  /// <param name="lapPause">The pause before a walk that reached the end starts over.</param>
  /// <param name="unknownRecheckAfter">How long an unknown answer stands before it is asked again; null never asks again.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, with what it passed, or null when no origin is due.</returns>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs</tests>
  public async Task<OriginPositionAsk?> AskAsync(int batchSize, int maxRead, TimeSpan lapPause, TimeSpan? unknownRecheckAfter,
      DateTimeOffset now, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT origin_service_id, event_ids, lap_ended, passed_unknown, passed_ineligible FROM {_prefix}wh_origin_position_ask($1, $2, $3, $4, $5)",
      connection);
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(lapPause);
    command.Parameters.AddWithValue(now);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = (object?)unknownRecheckAfter ?? DBNull.Value });
    command.Parameters.AddWithValue(maxRead);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new OriginPositionAsk(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), reader.GetBoolean(2)) {
      PassedUnknown = reader.GetInt32(3),
      PassedIneligible = reader.GetInt32(4),
    };
  }

  /// <summary>
  /// #2865: the next batch of received copies, of one audited origin, that count a superseding key at an inherited place
  /// its origin has not confirmed, not asked within <paramref name="recheckAfter"/> (<c>wh_place_check_ask</c>); marks
  /// them asked. Their origin's answer carries the key's place (<see cref="OriginPosition.SlotPlace"/>).
  /// </summary>
  /// <param name="batchSize">The most copies the batch names.</param>
  /// <param name="recheckAfter">How long an unanswered check waits before it is asked again.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, or null when no copy is due.</returns>
  /// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs</tests>
  public async Task<OriginPositionAsk?> AskPlacesAsync(int batchSize, TimeSpan recheckAfter, DateTimeOffset now,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT origin_service_id, event_ids FROM {_prefix}wh_place_check_ask($1, $2, $3)", connection);
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(recheckAfter);
    command.Parameters.AddWithValue(now);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new OriginPositionAsk(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), LapEnded: false);
  }

  /// <summary>
  /// #2865: applies the places one origin answered (<c>wh_apply_origin_places</c>): each answered copy that counts its
  /// key at another place moves to the origin's, and the sealed epochs of both places are refolded.
  /// </summary>
  /// <param name="originServiceId">The answering origin.</param>
  /// <param name="places">The answered events and the places the origin counts their keys at.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The copies moved.</returns>
  /// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs</tests>
  public async Task<int> ApplyPlacesAsync(Guid originServiceId, IReadOnlyList<(Guid EventId, long Place)> places, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(places);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand($"SELECT {_prefix}wh_apply_origin_places($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = places.Select(p => p.EventId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = places.Select(p => p.Place).ToArray() });
    command.Parameters.AddWithValue(now);
    return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// #2818: counts a repeated unknown answer for each of <paramref name="unknown"/> this service already recorded as unknown
  /// to <paramref name="originServiceId"/>, and resolves each that has now been answered unknown at least
  /// <paramref name="answersBeforeResolution"/> times (<c>wh_origin_position_resolve_unknown</c>): it is excluded from
  /// integrity (the #2588 mark, by this service) when its stream holds the origin's copy of it, a positioned event of the
  /// same origin and type with the same body; otherwise it is left for an operator. Called before the answer is filled,
  /// so the fill records only the events answered unknown for the first time.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="unknown">The events it answered unknown.</param>
  /// <param name="answersBeforeResolution">How many unknown answers resolve an event.</param>
  /// <param name="serviceName">This service's name, which the exclusion checks an event's first hop against.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each event resolved by this answer, and how.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs</tests>
  public async Task<IReadOnlyList<OriginPositionUnknownResolution>> ResolveRepeatedUnknownAsync(Guid originServiceId,
      IReadOnlyList<Guid> unknown, int answersBeforeResolution, string? serviceName, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(unknown);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    var resolved = new List<OriginPositionUnknownResolution>();
    await using (var command = new NpgsqlCommand(
      $"SELECT event_id, excluded FROM {_prefix}wh_origin_position_resolve_unknown($1, $2, $3, $4, $5)", connection, transaction)) {
      command.Parameters.AddWithValue(originServiceId);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown.ToArray() });
      command.Parameters.AddWithValue(answersBeforeResolution);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)serviceName ?? DBNull.Value });
      command.Parameters.AddWithValue(now);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        resolved.Add(new OriginPositionUnknownResolution(reader.GetGuid(0), reader.GetBoolean(1)));
      }
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return resolved;
  }

  /// <summary>The origin's side: what it can say about each asked event (<c>wh_origin_positions_of</c>).</summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  public Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken) =>
    PositionsOfAsync(eventIds, archive: null, cancellationToken);

  /// <summary>
  /// The origin's side: what it can say about each asked event (<c>wh_origin_positions_of</c>). #2863: while
  /// <paramref name="archive"/> still has objects whose events' positions it has not read back (objects archived before
  /// the archive kept positions, <see cref="PostgresObjectArchiveStore.HasObjectsAwaitingPositionsAsync"/>), an event found
  /// nowhere may be in one of them, so it is answered <c>unstamped</c> (not placed yet: the asker asks again on its next
  /// lap) rather than <c>unknown</c>, which the asker records, counts toward resolving the event and asks only once a day.
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="archive">This service's object archive store, or null when it has none.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_AnEventNotFoundIsNotPlacedYet_NotUnknownAsync</tests>
  public Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, PostgresObjectArchiveStore? archive,
      CancellationToken cancellationToken) =>
    PositionsOfAsync(eventIds, catalog: null, askerRenderings: null, archive, cancellationToken);

  /// <summary>
  /// The origin's side: what it can say about each asked event (<c>wh_origin_positions_of</c>), and, for an asked id it
  /// does not know, the position of the composite child a receiver derived that id for before #2266 (#2868). The events
  /// this service wrote under each asked id's composite are read by primary-key range
  /// (<c>wh_legacy_composite_child_candidates</c>), and an asked id that one of them recomputes to, through
  /// <paramref name="catalog"/>'s type for its stored name, is answered with that event's state and position.
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="catalog">This service's message types; null answers only the ids this store holds.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.cs:PositionsOf_AnswersALegacyChildId_WithTheChildsPositionAsync</tests>
  public Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      CancellationToken cancellationToken) =>
    PositionsOfAsync(eventIds, catalog, askerRenderings: null, cancellationToken);

  /// <summary>
  /// The origin's side (see <see cref="PositionsOfAsync(IReadOnlyList{Guid}, IMessageTypeCatalog?, CancellationToken)"/>),
  /// recomputing pre-#2266 child ids also with the renderings the asker sent of its own types (#2868), so a child it
  /// derived under another build of the contract assembly is placed too.
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="askerRenderings">The asker's renderings of the types it asked about (<see cref="RequestOriginPositions.TypeRenderings"/>), or null.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.cs:PositionsOf_WithTheAskersRendering_PlacesAChildItDerivedUnderAnotherBuildAsync</tests>
  public Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      IReadOnlyList<string>? askerRenderings, CancellationToken cancellationToken) =>
    PositionsOfAsync(eventIds, catalog, askerRenderings, archive: null, cancellationToken);

  /// <summary>
  /// The origin's answer to a position ask from an asker that sends no stored types (see
  /// <see cref="PositionsOfAsync(IReadOnlyList{Guid}, IMessageTypeCatalog?, IReadOnlyList{string}?, IReadOnlyList{AskedEventsOfType}?, PostgresObjectArchiveStore?, CancellationToken)"/>).
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="askerRenderings">The asker's renderings of the types it asked about (<see cref="RequestOriginPositions.TypeRenderings"/>), or null.</param>
  /// <param name="archive">This service's object archive store, or null when it has none.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_ALegacyChildIdIsStillPlaced_AndOnlyAnEventFoundNowhereWaitsAsync</tests>
  public Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      IReadOnlyList<string>? askerRenderings, PostgresObjectArchiveStore? archive, CancellationToken cancellationToken) =>
    PositionsOfAsync(eventIds, catalog, askerRenderings, askedTypes: null, archive, cancellationToken);

  /// <summary>
  /// The origin's whole answer to a position ask: what its store and archive table say about each asked event
  /// (<c>wh_origin_positions_of</c>); for an asked id it does not know, the position of the composite child a receiver
  /// derived that id for before #2266, recomputed with <paramref name="catalog"/> and <paramref name="askerRenderings"/>
  /// (#2868), or else the one event this service wrote before the legacy boundary under the asked id's composite prefix and
  /// ordinal whose version-free type is the one <paramref name="askedTypes"/> gives the id (#2962,
  /// <c>wh_legacy_child_copies</c>; none, or more than one, leaves it unknown); and, for what is still unknown after that,
  /// not placed yet while <paramref name="archive"/> is reading back objects archived before it kept positions (#2863). The
  /// legacy matches come first: an event the origin holds under another id is placed now, not answered not placed yet until
  /// the read-back finishes.
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="askerRenderings">The asker's renderings of the types it asked about (<see cref="RequestOriginPositions.TypeRenderings"/>), or null.</param>
  /// <param name="askedTypes">The version-free types the asker stores the asked events under (<see cref="RequestOriginPositions.AskedTypes"/>), or null.</param>
  /// <param name="archive">This service's object archive store, or null when it has none.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:PositionsOf_TheRealShape_PlacesTheChildByItsPrefixOrdinalAndType_WithNoHashAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:PositionsOf_TwoEventsOfTheAskedTypeAtTheOrdinal_StayUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.ByType.cs:PositionsOf_AnEventOfAnotherTypeAtTheOrdinal_StaysUnknownAsync</tests>
  public async Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      IReadOnlyList<string>? askerRenderings, IReadOnlyList<AskedEventsOfType>? askedTypes, PostgresObjectArchiveStore? archive,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    var lookups = await _storedPositionsAsync(eventIds, cancellationToken).ConfigureAwait(false);
    lookups = await _placeLegacyChildrenAsync(lookups, catalog, askerRenderings, cancellationToken).ConfigureAwait(false);
    lookups = await _placeByOrdinalAndTypeAsync(lookups, askedTypes, cancellationToken).ConfigureAwait(false);
    return await _notPlacedYetWhileReadingBackAsync(lookups, archive, cancellationToken).ConfigureAwait(false);
  }

  // What the store and the archive table say about each asked event.
  private async Task<List<OriginPositionLookup>> _storedPositionsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT event_id, state, commit_sequence, tenant_scope, event_type, stream_id, slot_place FROM {_prefix}wh_origin_positions_of($1)", connection);
    var asked = eventIds.Take(MAX_EVENTS_PER_ANSWER).ToArray();
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = asked });
    var lookups = new List<OriginPositionLookup>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      lookups.Add(new OriginPositionLookup(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetInt64(6)));
    }
    return lookups;
  }

  // #2868: an unknown asked id that is a composite child's pre-#2266 id is answered with the origin's copy of the child.
  private async Task<List<OriginPositionLookup>> _placeLegacyChildrenAsync(List<OriginPositionLookup> lookups, IMessageTypeCatalog? catalog,
      IReadOnlyList<string>? askerRenderings, CancellationToken cancellationToken) {
    var unknown = lookups.Where(l => l.State == UNKNOWN).Select(l => l.EventId).ToArray();
    if ((catalog is null && askerRenderings is not { Count: > 0 }) || unknown.Length == 0) {
      return lookups;
    }
    var matches = LegacyCompositeChildIds.Match(unknown,
      await _legacyCandidatesAsync(unknown, cancellationToken).ConfigureAwait(false),
      LegacyCompositeChildIds.Renderings(catalog, askerRenderings));
    return await _answeredWithAsync(lookups, matches, cancellationToken).ConfigureAwait(false);
  }

  // #2962: an unknown asked id is answered with the one event written here before the legacy boundary under its composite
  // prefix and ordinal whose version-free type is the asker's: its copy of a child the asker derived another id for.
  private async Task<List<OriginPositionLookup>> _placeByOrdinalAndTypeAsync(List<OriginPositionLookup> lookups,
      IReadOnlyList<AskedEventsOfType>? askedTypes, CancellationToken cancellationToken) {
    var types = LegacyCompositeChildIds.AskedTypesById(askedTypes);
    var unknown = lookups.Where(l => l.State == UNKNOWN && types.ContainsKey(l.EventId)).Select(l => l.EventId).ToArray();
    if (unknown.Length == 0) {
      return lookups;
    }
    var matches = LegacyCompositeChildIds.MatchByOrdinalAndType(
      await _legacyCopiesAsync(unknown, cancellationToken).ConfigureAwait(false), types);
    return await _answeredWithAsync(lookups, matches, cancellationToken).ConfigureAwait(false);
  }

  // Each matched asked id answered with its copy's state and position.
  private async Task<List<OriginPositionLookup>> _answeredWithAsync(List<OriginPositionLookup> lookups,
      Dictionary<Guid, LegacyChildCandidate> matches, CancellationToken cancellationToken) {
    if (matches.Count == 0) {
      return lookups;
    }
    // #2865: a superseding child's key place is answered under the legacy id too, read from the child's own id.
    var places = (await _storedPositionsAsync([.. matches.Values.Select(c => c.EventId).Distinct()], cancellationToken)
      .ConfigureAwait(false)).ToDictionary(l => l.EventId, l => l.SlotPlace);
    return lookups.ConvertAll(l => matches.TryGetValue(l.EventId, out var child)
      ? new OriginPositionLookup(l.EventId, child.State, child.CommitSequence, child.TenantScope, child.EventType, child.StreamId,
          places[child.EventId])
      : l);
  }

  // #2863: while the archive reads back objects archived before it kept positions, an event found nowhere is not placed yet.
  private static async Task<List<OriginPositionLookup>> _notPlacedYetWhileReadingBackAsync(List<OriginPositionLookup> lookups,
      PostgresObjectArchiveStore? archive, CancellationToken cancellationToken) {
    if (archive is null || !lookups.Exists(l => l.State == UNKNOWN)
        || !await archive.HasObjectsAwaitingPositionsAsync(cancellationToken).ConfigureAwait(false)) {
      return lookups;
    }
    return lookups.ConvertAll(l => l.State == UNKNOWN ? l with { State = UNSTAMPED } : l);
  }

  /// <summary>
  /// #2867: the asker's side, after an origin answered events unknown: each of them held under that origin without a
  /// position whose first hop names another known origin goes to it (<c>wh_integrity_return_disowned</c>). The origin
  /// disowned the row, so the service its first hop names (for a redelivery child, the one that answered it) is the only
  /// one left that can have written it, and the next ask goes there. A fan-out child is marked
  /// <see cref="EventFlags.AnsweredByWriter"/>, so the correction keeps it there.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="eventIds">The events it answered unknown.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each event moved, and the origin it went to.</returns>
  /// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:ReturnDisowned_MovesWhatTheOwnerDisowned_ToItsAnswerer_AndNothingElseAsync</tests>
  public async Task<IReadOnlyList<(Guid EventId, Guid Origin)>> ReturnDisownedAsync(Guid originServiceId, IReadOnlyList<Guid> eventIds,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT event_id, to_origin FROM {_prefix}wh_integrity_return_disowned($1, $2)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    var moved = new List<(Guid, Guid)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      moved.Add((reader.GetGuid(0), reader.GetGuid(1)));
    }
    return moved;
  }

  /// <summary>
  /// #2868: the asker's own rendering of the types of <paramref name="eventIds"/> (version and all, as its build renders
  /// them), sent with its position ask so an origin on another build recomputes the pre-#2266 child ids it derived.
  /// </summary>
  /// <param name="eventIds">The events being asked about.</param>
  /// <param name="catalog">This service's message types.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One rendering per distinct type the catalog knows.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsTheVersionFreeStoredTypeOfEachAskedEvent_GroupedByTypeAsync</tests>
  public async Task<IReadOnlyList<string>> TypeRenderingsAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog catalog,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(catalog);
    return (await AskTypesAsync(eventIds, catalog, cancellationToken).ConfigureAwait(false)).Renderings!;
  }

  /// <summary>
  /// What a position ask says about the types of <paramref name="eventIds"/>, from one read of the asker's store: the
  /// version-free type each is stored under, grouped by type (#2962), with which an origin places a composite child the
  /// asker derived another id for; and, with a <paramref name="catalog"/>, the asker's own rendering of each type, version
  /// and all (#2868).
  /// </summary>
  /// <param name="eventIds">The events being asked about.</param>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The renderings (null without a catalog) and the stored types.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsTheVersionFreeStoredTypeOfEachAskedEvent_GroupedByTypeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsTheAskersOwnRenderingOfTheAskedEventsTypesAsync</tests>
  public async Task<OriginPositionAskTypes> AskTypesAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT es.event_id, es.event_type FROM {_prefix}wh_event_store es WHERE es.event_id = ANY($1)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    var stored = new List<(Guid Id, string Type)>();
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        stored.Add((reader.GetGuid(0), reader.GetString(1)));
      }
    }
    IReadOnlyList<string>? renderings = null;
    if (catalog is not null) {
      var render = LegacyCompositeChildIds.LegacyTypeNames(catalog);
      // A type stored under more than one name (with and without its version) renders once.
      renderings = [.. stored.Select(s => s.Type).Distinct(StringComparer.Ordinal).Select(render).OfType<string>().Distinct(StringComparer.Ordinal)];
    }
    List<AskedEventsOfType> asked = [.. stored
      .GroupBy(s => EventTypeMatchingHelper.NormalizeTypeName(s.Type), StringComparer.Ordinal)
      .OrderBy(g => g.Key, StringComparer.Ordinal)
      .Select(g => new AskedEventsOfType(g.Key, [.. g.Select(s => s.Id)]))];
    return new OriginPositionAskTypes(renderings, asked);
  }

  // #2868: the events this service wrote under each unknown id's composite, before the legacy boundary.
  private async Task<List<LegacyChildCandidate>> _legacyCandidatesAsync(Guid[] unknown, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT event_id, causation_id, event_type, state, commit_sequence, tenant_scope, stream_id FROM {_prefix}wh_legacy_composite_child_candidates($1, $2)",
      connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown });
    command.Parameters.AddWithValue(MAX_CANDIDATES_PER_COMPOSITE);
    var candidates = new List<LegacyChildCandidate>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      candidates.Add(new LegacyChildCandidate(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2),
        reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetGuid(6)));
    }
    return candidates;
  }

  // #2962: the events this service wrote at each asked id's composite prefix and ordinal, before the legacy boundary.
  private async Task<List<LegacyChildCopy>> _legacyCopiesAsync(Guid[] unknown, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      $"SELECT asked_id, event_id, event_type, state, commit_sequence, tenant_scope, stream_id, truncated FROM {_prefix}wh_legacy_child_copies($1, $2)",
      connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown });
    command.Parameters.AddWithValue(MAX_COPIES_PER_ASKED_ID);
    var copies = new List<LegacyChildCopy>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      copies.Add(new LegacyChildCopy(reader.GetGuid(0),
        new LegacyChildCandidate(reader.GetGuid(1), CausationId: null, reader.GetString(2), reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetGuid(6)),
        reader.GetBoolean(7)));
    }
    return copies;
  }

  // One row of wh_origin_position_fill_plan: an event of the answering origin, with its origin stream version (#2800), so a
  // fill that lands where the version already placed the event changes nothing.
  private static StoredStreamEvent _planned(NpgsqlDataReader reader, Guid origin) =>
    new(reader.GetGuid(1), reader.GetInt64(2), origin, reader.IsDBNull(3) ? 0 : reader.GetInt64(3)) {
      OriginStreamVersion = reader.IsDBNull(5) ? null : reader.GetInt64(5),
    };

  /// <summary>
  /// The receiver's side: applies one origin's answer in one transaction. The streams the fill touches are locked and
  /// that origin's events of them read (<c>wh_origin_position_fill_plan</c>), with the cursors that read those streams and
  /// the event types each one's perspective handles (<c>wh_origin_position_fill_readers</c>). Each cursor whose own events'
  /// replay order the fill changes (<see cref="ReceivedStreamOrder.FirstSlotTheFillChanges"/>) is rewound from the first
  /// changed version (#2571); the positions are filled, NULL ones only, and the unknown answers recorded
  /// (<c>wh_fill_origin_positions</c>).
  /// </summary>
  /// <param name="answer">The origin's answer.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the fill did.</returns>
  public async Task<OriginPositionFillResult> FillAsync(OriginPositionsAnswer answer, DateTimeOffset now, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(answer);
    var fills = new Dictionary<Guid, long>();
    foreach (var position in answer.Positions) {
      fills[position.EventId] = position.CommitSequence;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    var streams = new Dictionary<Guid, List<(StoredStreamEvent Event, string Type)>>();
    await using (var plan = new NpgsqlCommand(
      $"SELECT stream_id, event_id, version, origin_commit_sequence, event_type, origin_stream_version FROM {_prefix}wh_origin_position_fill_plan($1, $2)",
      connection, transaction)) {
      plan.Parameters.AddWithValue(answer.OriginServiceId);
      plan.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = fills.Keys.ToArray() });
      await using var reader = await plan.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stream = reader.GetGuid(0);
        if (!streams.TryGetValue(stream, out var events)) {
          streams[stream] = events = [];
        }
        events.Add((_planned(reader, answer.OriginServiceId), reader.GetString(4)));
      }
    }
    var rewinds = new List<(Guid Stream, string Perspective, Guid Trigger)>();
    if (streams.Count > 0) {
      await using var readers = new NpgsqlCommand(
        $"SELECT stream_id, perspective_name, event_types FROM {_prefix}wh_origin_position_fill_readers($1)", connection, transaction);
      readers.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = streams.Keys.ToArray() });
      await using var reader = await readers.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stream = reader.GetGuid(0);
        var types = reader.IsDBNull(2) ? null : reader.GetFieldValue<string[]>(2);
        if (ReceivedStreamOrder.FirstSlotTheFillChanges(_eventsRead(streams[stream], types), fills) is StoredStreamEvent first) {
          rewinds.Add((stream, reader.GetString(1), first.EventId));
        }
      }
    }
    // #2591: each rewind starts no earlier than the reap floor; one with no floor is skipped and reported.
    var (floored, skipped) = await _reapFloorAsync(connection, transaction, rewinds, cancellationToken).ConfigureAwait(false);
    rewinds = floored;
    OriginPositionFillResult result;
    await using (var fill = new NpgsqlCommand(
      $"SELECT filled, unknown_recorded, perspectives_rewound FROM {_prefix}wh_fill_origin_positions($1, $2, $3, $4, $5, $6, $7, $8)",
      connection, transaction)) {
      fill.Parameters.AddWithValue(answer.OriginServiceId);
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = fills.Keys.ToArray() });
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = fills.Values.ToArray() });
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = answer.Unknown.ToArray() });
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Stream).ToArray() });
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = rewinds.Select(r => r.Perspective).ToArray() });
      fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Trigger).ToArray() });
      fill.Parameters.AddWithValue(now);
      await using var reader = await fill.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      result = new OriginPositionFillResult(reader.GetInt32(0), reader.GetInt32(1),
        rewinds.Select(r => r.Stream).Concat(skipped.Select(r => r.StreamId)).Distinct().Count(),
        reader.GetInt32(2), skipped.Count, skipped.FirstOrDefault());
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return result;
  }

  /// <summary>
  /// #2591: the rewinds the fill asked for, each moved to its reap floor (<c>wh_rewind_reap_floor</c>): the first event at
  /// or after its trigger that still has a body and that the perspective reads. A rewind with no floor cannot replay
  /// anything; it is returned among the skipped ones, and the fill does not make it.
  /// </summary>
  private async Task<(List<(Guid Stream, string Perspective, Guid Trigger)> Floored, List<OriginPositionSkippedRewind> Skipped)> _reapFloorAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, List<(Guid Stream, string Perspective, Guid Trigger)> rewinds,
      CancellationToken cancellationToken) {
    var floored = new List<(Guid Stream, string Perspective, Guid Trigger)>(rewinds.Count);
    var skipped = new List<OriginPositionSkippedRewind>();
    if (rewinds.Count == 0) {
      return (floored, skipped);
    }
    await using var floor = new NpgsqlCommand(
      $"SELECT stream_id, perspective_name, asked_trigger_event_id, trigger_event_id FROM {_prefix}wh_rewind_reap_floor($1, $2, $3)",
      connection, transaction);
    floor.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Stream).ToArray() });
    floor.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = rewinds.Select(r => r.Perspective).ToArray() });
    floor.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Trigger).ToArray() });
    await using var reader = await floor.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      if (reader.IsDBNull(3)) {
        skipped.Add(new OriginPositionSkippedRewind(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
      } else {
        floored.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(3)));
      }
    }
    return (floored, skipped);
  }

  // #2571: the origin's events a perspective replays, those of the types its association rows name. #2601: none when it
  // has no association rows. The store queues a perspective only the types its rows name (the fan-out joins them), and a
  // service's startup deletes the rows of a perspective it no longer runs, so a cursor with none is one nothing here runs:
  // rewinding it would queue a replay no runner takes.
  private static StoredStreamEvent[] _eventsRead(List<(StoredStreamEvent Event, string Type)> events, string[]? types) =>
    types is null
      ? []
      : [.. events.Where(e => Array.IndexOf(types, e.Type) >= 0).Select(e => e.Event)];

  /// <summary>Per origin, the eligible received events still held without a position (<c>wh_origin_positions_unfilled</c>).</summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The count per origin; origins with none are left out.</returns>
  public async Task<IReadOnlyList<(Guid OriginServiceId, long Unfilled)>> UnfilledAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand($"SELECT origin_service_id, unfilled FROM {_prefix}wh_origin_positions_unfilled()", connection);
    var counts = new List<(Guid, long)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      counts.Add((reader.GetGuid(0), reader.GetInt64(1)));
    }
    return counts;
  }
}
