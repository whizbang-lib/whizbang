// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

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
  /// #3087: the request a placed-child re-ask is asked under, recorded on each asked child's re-ask row; the ask is sent
  /// with it, and only an answer to it settles those rows. Null for the other asks, which are sent under a request id of
  /// their own.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  public Guid? RequestId { get; init; }

  /// <summary>
  /// #2862: rows the batch read past without asking because no integrity digest counts them (an exempt type, an ephemeral
  /// event, one delivered at most once, or one excluded from integrity): their position decides nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public int PassedIneligible { get; init; }

  /// <summary>
  /// #3010: a re-ask of children this service holds already placed under their legacy ids, without the origin's id
  /// (<see cref="OriginPositionStore.AskPlacedChildrenAsync"/>): sent with the held set of the asked ids' own prefixes
  /// (<see cref="OriginPositionStore.HeldUnderPrefixesOfAsync"/>), so the origin answers each by correspondence with its id.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  public bool PlacementReask { get; init; }

  /// <summary>
  /// #3345: for a surplus ask, where this service holds each asked event (<see cref="RequestOriginPositions.HeldPositions"/>),
  /// so the origin can say which of them it purged with their stream. Null for the other asks.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  public IReadOnlyList<HeldPosition>? HeldPositions { get; init; }
}

/// <summary>#2962: what a position ask carries of the composite prefixes of its events the origin answered unknown before.</summary>
/// <param name="Held">Every event held from the origin under those prefixes (<see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>).</param>
/// <param name="PrefixesLeftOut">Prefixes holding the bound or more, left out: their children stay unknown.</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
public sealed record OriginPositionHeldSet(IReadOnlyList<HeldEvent> Held, int PrefixesLeftOut);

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
  string? EventType = null, Guid? StreamId = null, long? SlotPlace = null) {
  /// <summary>#2991: for a child placed by correspondence, its copy's own id (<see cref="OriginPosition.OriginEventId"/>).</summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  public Guid? OriginEventId { get; init; }
  /// <summary>#2994: the version it appended the event at in its stream, for an event it wrote and holds; null otherwise.</summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public long? StreamVersion { get; init; }
}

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
  int RewindsSkipped = 0, OriginPositionSkippedRewind? FirstSkippedRewind = null) {
  /// <summary>
  /// #2994: received events given the origin stream version the answer carried, where they held none. Zero while stream
  /// order rule 1 is in force. No rewind is declared for them here: the received-stream re-sequence stores each stream
  /// whose order the versions change and rewinds its perspectives, capped per pass.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public int StreamVersionsFilled { get; init; }

  /// <summary>
  /// #3087: placed-child re-asks the answer answered from an instance below the level that names composite child ids: not
  /// evidence, so their asks were given back and the question stays open.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
  public int PlacedChildReasksGivenBack { get; init; }

  /// <summary>
  /// #3266: positioned events of a sealed epoch's surplus the answer said the origin does not hold (an answer at the level
  /// that names composite children's ids): recorded lost, and stated in the <c>origin_lost_positioned_events</c> health fact.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  public int OriginLost { get; init; }
}

/// <summary>#3086: an origin judged to answer unknown for nearly everything.</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="Answered">Its recent answered count.</param>
/// <param name="Unknown">How many of them were unknown.</param>
/// <param name="Since">Since when it is judged so.</param>
/// <param name="FirstReport">Whether this read is the first to report it.</param>
/// <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
public readonly record struct UnknownHeavyOrigin(Guid OriginServiceId, long Answered, long Unknown, DateTimeOffset Since, bool FirstReport);

/// <summary>
/// #2818: an event its origin answered unknown at least the resolution bound's number of times: excluded from integrity by
/// rule (its stream holds the origin's copy of it), or left for an operator to exclude.
/// </summary>
/// <param name="EventId">The event.</param>
/// <param name="Excluded">True when it was excluded by rule; false when it waits for an operator.</param>
/// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
public sealed record OriginPositionUnknownResolution(Guid EventId, bool Excluded) {
  /// <summary>
  /// #3015: true when this answer escalated the event to an operator: the first answer at or past the bound that leaves it
  /// for one. A later answer reports it unresolved again without escalating it, so an event is escalated once.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  public bool Escalated { get; init; }
}

/// <summary>
/// #3281: one batch of an origin's pass of asking the children of its twinned composites again
/// (<see cref="OriginPositionStore.AskTwinnedChildrenAgainAsync"/>).
/// </summary>
/// <param name="OriginServiceId">The origin whose pass the batch ran.</param>
/// <param name="RowsRead">The origin's unknown rows the batch read, at most the batch's bound.</param>
/// <param name="MadeDue">The children of twinned composites among them made due at once.</param>
/// <param name="Finished">True when the batch read fewer rows than it may: the origin's pass ended.</param>
/// <docs>resilience/legacy-composite-children#the-re-ask-runs-in-bounded-batches</docs>
public readonly record struct TwinnedChildReaskBatch(Guid OriginServiceId, int RowsRead, int MadeDue, bool Finished);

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
  /// #2962: the most events read under one composite prefix, from the store and from the archive table each, when an
  /// origin places a composite's children by their correspondence with the asker's. A read that reaches it leaves the
  /// prefix's children unknown, since what lies past it is not compared.
  /// </summary>
  public const int MAX_COPIES_PER_PREFIX = 128;

  /// <summary>
  /// #2962: the most events an asker sends as held under one composite prefix
  /// (<see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>). A prefix holding more is left out of the ask and logged,
  /// and its children stay unknown.
  /// </summary>
  public const int MAX_HELD_PER_PREFIX = 64;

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
  public Task<OriginPositionAsk?> AskAsync(int batchSize, int maxRead, TimeSpan lapPause, TimeSpan? unknownRecheckAfter,
      DateTimeOffset now, CancellationToken cancellationToken) =>
    AskAsync(batchSize, maxRead, lapPause, unknownRecheckAfter, unknownBound: null, backoffFactor: null, now, cancellationToken);

  /// <summary>
  /// #3015: takes the next batch to ask one origin for (see
  /// <see cref="AskAsync(int, int, TimeSpan, TimeSpan?, DateTimeOffset, CancellationToken)"/>), and backs off an event its
  /// origin keeps answering unknown: once it has been answered unknown <paramref name="unknownBound"/> times or more, it
  /// waits <paramref name="unknownRecheckAfter"/> × <paramref name="backoffFactor"/>^(answers − bound + 1) since it was last
  /// asked, instead of <paramref name="unknownRecheckAfter"/>.
  /// </summary>
  /// <param name="batchSize">The most events the batch asks about.</param>
  /// <param name="maxRead">The most held rows the batch reads; never fewer than <paramref name="batchSize"/>.</param>
  /// <param name="lapPause">The pause before a walk that reached the end starts over.</param>
  /// <param name="unknownRecheckAfter">How long an unknown answer stands before it is asked again; null never asks again.</param>
  /// <param name="unknownBound">The unknown answers from which the wait grows; null keeps it at the recheck interval.</param>
  /// <param name="backoffFactor">How much the wait grows with each unknown answer from the bound on; null keeps it.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, with what it passed, or null when no origin is due.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Ask_PastTheBound_WaitsTheRecheckTimesTheFactorToThePowerOfTheAnswersPastIt_AndWithoutTheBoundAsBeforeAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One call of wh_origin_position_ask: each value is one of its arguments, plus the cancellation.")]
  public Task<OriginPositionAsk?> AskAsync(int batchSize, int maxRead, TimeSpan lapPause, TimeSpan? unknownRecheckAfter,
      int? unknownBound, double? backoffFactor, DateTimeOffset now, CancellationToken cancellationToken) =>
    AskAsync(batchSize, maxRead, lapPause, unknownRecheckAfter, unknownBound, backoffFactor, now,
      suppressRecheckStampOrigins: null, cancellationToken);

  /// <summary>
  /// As <see cref="AskAsync(int, int, TimeSpan, TimeSpan?, int?, double?, DateTimeOffset, CancellationToken)"/>, skipping the
  /// <c>wh_origin_position_unknown.recorded_at</c> update for any origin in <paramref name="suppressRecheckStampOrigins"/>
  /// whose over-budget batch will not be sent over the wire (#3201).
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:CatchUp_AnUnanswerableOriginOverOrdinaryBudget_DoesNotBumpUnknownRecheckWithoutSendingAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One call of wh_origin_position_ask: each value is one of its arguments, plus the cancellation.")]
  public async Task<OriginPositionAsk?> AskAsync(int batchSize, int maxRead, TimeSpan lapPause, TimeSpan? unknownRecheckAfter,
      int? unknownBound, double? backoffFactor, DateTimeOffset now, IReadOnlyCollection<Guid>? suppressRecheckStampOrigins,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, event_ids, lap_ended, passed_unknown, passed_ineligible FROM {_prefix}wh_origin_position_ask($1, $2, $3, $4, $5, $6, $7, $8)",
      connection);
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(lapPause);
    command.Parameters.AddWithValue(now);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = (object?)unknownRecheckAfter ?? DBNull.Value });
    command.Parameters.AddWithValue(maxRead);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)unknownBound ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Double, Value = (object?)backoffFactor ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      Value = suppressRecheckStampOrigins is { Count: > 0 } origins ? origins.ToArray() : DBNull.Value,
    });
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
    await using var command = new WhizbangNpgsqlCommand(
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
  /// #3266: the next batch of one audited origin's surplus checks (<c>wh_origin_surplus_ask</c>): positioned events of a
  /// sealed epoch this service holds more of than the origin folded, not confirmed held and not asked within
  /// <paramref name="recheckAfter"/>; marks them asked. It first lets go of the checks the seal passed or an operator excluded,
  /// and states the <c>origin_lost_positioned_events</c> health fact.
  /// </summary>
  /// <param name="batchSize">The most events the batch names.</param>
  /// <param name="recheckAfter">How long an asked check waits for its answer, and a lost one before it is asked again.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, or null when no check is due.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Step_AsksTheOriginAboutASealedEpochsSurplus_AmongItsReasksAsync</tests>
  public async Task<OriginPositionAsk?> AskSurplusAsync(int batchSize, TimeSpan recheckAfter, DateTimeOffset now,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, event_ids FROM {_prefix}wh_origin_surplus_ask($1, $2, $3)", connection);
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(recheckAfter);
    command.Parameters.AddWithValue(now);
    OriginPositionAsk ask;
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        return null;
      }
      ask = new OriginPositionAsk(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), LapEnded: false);
    }
    return ask with { HeldPositions = await _heldPositionsAsync(connection, ask.EventIds, cancellationToken).ConfigureAwait(false) };
  }

  // #3345: where this service holds each surplus event it asks about, read by primary key.
  private async Task<List<HeldPosition>> _heldPositionsAsync(NpgsqlConnection connection, IReadOnlyList<Guid> eventIds,
      CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_id, stream_id, origin_commit_sequence FROM {_prefix}wh_event_store WHERE event_id = ANY($1) AND origin_commit_sequence IS NOT NULL",
      connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    var held = new List<HeldPosition>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      held.Add(new HeldPosition(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
    }
    return held;
  }

  /// <summary>
  /// #3345: the origin's side. Of the events an asker holds and this service answered unknown, those it proves a purge of
  /// their whole stream covered and it no longer counts (<c>wh_origin_purged_events</c>).
  /// </summary>
  /// <param name="held">The events, each with its stream and its position here as the asker holds them.</param>
  /// <param name="margin">How long before the purge the next event still held must have been stored.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The events proven purged; empty when none is.</returns>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:PurgedOf_ProvesOnlyAnEventThePurgeCovered_ThatTheOriginNoLongerCountsAsync</tests>
  public async Task<IReadOnlyList<Guid>> PurgedOfAsync(IReadOnlyList<HeldPosition> held, TimeSpan margin, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(held);
    if (held.Count == 0) {
      return [];
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT event_id FROM {_prefix}wh_origin_purged_events($1, $2, $3, $4)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = held.Select(h => h.EventId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = held.Select(h => h.StreamId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = held.Select(h => h.CommitSequence).ToArray() });
    command.Parameters.AddWithValue(margin);
    var purged = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      purged.Add(reader.GetGuid(0));
    }
    return purged;
  }

  /// <summary>
  /// #3345: the asker's side. Excludes by rule the events of a sealed epoch's surplus the origin answered it does not hold and
  /// proved purged (<c>wh_origin_surplus_exclude_purged</c>), through the reversible exclusion, each at most once ever.
  /// </summary>
  /// <param name="originServiceId">The answering origin.</param>
  /// <param name="purged">The events it proved purged.</param>
  /// <param name="serviceName">This service's name; an event written here is never excluded.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many events this call excluded.</returns>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:ExcludePurged_ExcludesTheNamedLostOnes_ByRule_OnceAndNeverAgainAfterAnUnexcludeAsync</tests>
  public async Task<int> ExcludePurgedSurplusAsync(Guid originServiceId, IReadOnlyList<Guid> purged, string? serviceName, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(purged);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_origin_surplus_exclude_purged($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = purged.ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)serviceName ?? DBNull.Value });
    command.Parameters.AddWithValue(now);
    return ((Guid[])(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!).Length;
  }

  /// <summary>
  /// #3067: takes the next batch of one origin's composite children (an origin that answered as this release does, with
  /// stream versions) held placed under their legacy ids with no origin id recorded, in streams recorded as a settled
  /// identity difference (<c>wh_placed_child_reask_ask</c>): children placed while a release that kept no origin id ran on
  /// either side. Each is asked at most three times, the wait doubling from <paramref name="recheckAfter"/>. Reads at most
  /// <see cref="OriginPositionFillOptions.DEFAULT_PLACED_CHILD_REASK_MAX_ROWS_READ"/> held events.
  /// </summary>
  /// <param name="batchSize">The most events the batch names.</param>
  /// <param name="recheckAfter">The wait after the first ask; it doubles after each.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, marked as a placement re-ask, or null when none is due.</returns>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs</tests>
  public Task<OriginPositionAsk?> AskPlacedChildrenAsync(int batchSize, TimeSpan recheckAfter, DateTimeOffset now,
      CancellationToken cancellationToken) =>
    AskPlacedChildrenAsync(batchSize, OriginPositionFillOptions.DEFAULT_PLACED_CHILD_REASK_MAX_ROWS_READ, recheckAfter, now,
      cancellationToken);

  /// <summary>
  /// #3067: as <see cref="AskPlacedChildrenAsync(int, TimeSpan, DateTimeOffset, CancellationToken)"/>, reading at most
  /// <paramref name="maxRead"/> held events of the identity streams to find the children (1308): a composite child is one
  /// a composite's fan-out stamped (<see cref="EventFlags.NoRebroadcast"/>), read through the stream index, and the next
  /// ask goes on where this one stopped.
  /// </summary>
  /// <param name="batchSize">The most events the batch names.</param>
  /// <param name="maxRead">The most held events the ask reads (<see cref="OriginPositionFillOptions.PlacedChildReaskMaxRowsRead"/>).</param>
  /// <param name="recheckAfter">The wait after the first ask; it doubles after each.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, marked as a placement re-ask, or null when none is due.</returns>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_AsksThePlacedChildrenOfAnIdentityStream_WithTheHeldSetOfTheirOwnPrefix_AndOnceAsync</tests>
  public async Task<OriginPositionAsk?> AskPlacedChildrenAsync(int batchSize, int maxRead, TimeSpan recheckAfter, DateTimeOffset now,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, event_ids FROM {_prefix}wh_placed_child_reask_ask($1, $2, $3, p_max_read => $4, p_request_id => $5)", connection);
    // #3087: the request the batch is asked under, recorded on each asked child; only an answer to it settles them.
    Guid requestId = TrackedGuid.New();
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(recheckAfter);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(maxRead);
    command.Parameters.AddWithValue(requestId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new OriginPositionAsk(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), LapEnded: false) { PlacementReask = true, RequestId = requestId };
  }

  /// <summary>
  /// #2994: takes the next batch of one origin's received events that hold a commit sequence and no origin stream version
  /// (<c>wh_origin_version_ask_among</c>), advancing that origin's walk past the rows it read. Nothing while stream order rule 1
  /// is in force.
  /// </summary>
  /// <param name="batchSize">The most events the batch names.</param>
  /// <param name="maxRead">The most rows the batch reads: it reads past the rows that already hold a version.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch; one with no events when the rows it read all hold a version (#3084: the lane is not read through,
  /// so the caller goes on); or null when nothing is left to read: rule 1 is in force, or no origin has a row after its
  /// walk's position.</returns>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_NamesTheReceivedEventsThatHoldASequenceAndNoVersion_InTheOriginsOrder_AndAdvancesPastWhatItReadAsync</tests>
  public Task<OriginPositionAsk?> AskVersionsAsync(int batchSize, int maxRead, DateTimeOffset now, CancellationToken cancellationToken) =>
    AskVersionsAsync(batchSize, maxRead, now, origins: null, cancellationToken);

  /// <summary>
  /// #3084: as <see cref="AskVersionsAsync(int, int, DateTimeOffset, CancellationToken)"/>, taking only an origin in
  /// <paramref name="origins"/>, those the caller can send to, so an origin it cannot ask is never counted as asked.
  /// </summary>
  /// <param name="batchSize">The most events the batch names.</param>
  /// <param name="maxRead">The most rows the batch reads.</param>
  /// <param name="now">The clock.</param>
  /// <param name="origins">The origins the caller can ask; null for every origin.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch, empty when it read only versioned rows, or null when nothing is left to read.</returns>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync</tests>
  public async Task<OriginPositionAsk?> AskVersionsAsync(int batchSize, int maxRead, DateTimeOffset now, IReadOnlyCollection<Guid>? origins,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, event_ids FROM {_prefix}wh_origin_version_ask_among($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(batchSize);
    command.Parameters.AddWithValue(maxRead);
    command.Parameters.AddWithValue(now);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)origins?.ToArray() ?? DBNull.Value });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new OriginPositionAsk(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), LapEnded: false);
  }

  /// <summary>
  /// #3084: the origins the version walk holds events without a version from that are not in <paramref name="origins"/>,
  /// those the caller can send to (<c>wh_origin_version_unaskable</c>).
  /// </summary>
  /// <param name="origins">The origins the caller can ask.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The origins it cannot ask, in id order.</returns>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync</tests>
  public async Task<IReadOnlyList<Guid>> UnaskableVersionOriginsAsync(IReadOnlyCollection<Guid> origins, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(origins);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT origin_service_id FROM {_prefix}wh_origin_version_unaskable($1)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = origins.ToArray() });
    var unaskable = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      unaskable.Add(reader.GetGuid(0));
    }
    return unaskable;
  }

  /// <summary>
  /// #2994: an origin of an earlier release answered without stream versions (<c>wh_origin_version_ask_again</c>): its
  /// version walk is set back to the first of <paramref name="eventIds"/> still held from it with a commit sequence and
  /// no version, and held until <paramref name="notBefore"/>, so its history is asked again once it is upgraded.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="eventIds">The events its answer named.</param>
  /// <param name="notBefore">When the origin may be asked again.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>True when the walk was set back; false when no named event still lacks a version.</returns>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:AnAnswerFromAnOriginOfAnEarlierRelease_SetsTheWalkBack_AndWaits_SoItsHistoryIsAskedAgainAsync</tests>
  public async Task<bool> AskVersionsAgainAsync(Guid originServiceId, IReadOnlyList<Guid> eventIds, DateTimeOffset notBefore,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_origin_version_ask_again($1, $2, $3)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    command.Parameters.AddWithValue(notBefore);
    return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long;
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
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_apply_origin_places($1, $2, $3, $4)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = places.Select(p => p.EventId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = places.Select(p => p.Place).ToArray() });
    command.Parameters.AddWithValue(now);
    return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// #3076: records an unknown answer from an origin release that cannot place composite children (one that answers without
  /// stream versions), for each of <paramref name="unknown"/> that is a composite child held from
  /// <paramref name="originServiceId"/> without its position (<c>wh_origin_position_record_unable_answers</c>): one more
  /// unable answer, which the unknown-answer bound and its backoff do not count. The caller leaves the events it returns out
  /// of the answer it resolves and fills, so they are never counted there either.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="unknown">The events it answered unknown.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The composite children it recorded.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnUnknownAnsweredByAReleaseThatCouldNotPlaceChildren_IsAskedAgainNow_UnderTheCycleBudgetAsync</tests>
  public Task<IReadOnlySet<Guid>> RecordUnableAnswersAsync(Guid originServiceId, IReadOnlyList<Guid> unknown, DateTimeOffset now,
      CancellationToken cancellationToken) =>
    _recordUnableAsync("wh_origin_position_record_unable_answers", originServiceId, unknown, now, cancellationToken);

  /// <summary>
  /// #3264: records an unknown answer from an origin release that names composite child ids but cannot set a legacy twin
  /// aside (below <see cref="IntegrityCapability.SETS_ASIDE_LEGACY_TWINS"/>), for each of <paramref name="unknown"/> that is
  /// a legacy child held from <paramref name="originServiceId"/> without its position, under a composite that holds such a
  /// twin, other than the twin's own legacy copy (<c>wh_origin_position_record_unable_twin_answers</c>): one more unable
  /// answer, which the unknown-answer bound and its backoff do not count. The caller leaves the events it returns out of the
  /// answer it resolves and fills.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="unknown">The events it answered unknown.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The legacy children it recorded.</returns>
  /// <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceOriginBeforeTwinSetAsideTests.cs:AConsumerUpgradedBeforeItsOrigin_NeverCountsTheOldOriginsUnknownForATwinsSiblings_AndSealsToTheHeadAsync</tests>
  public Task<IReadOnlySet<Guid>> RecordUnableTwinAnswersAsync(Guid originServiceId, IReadOnlyList<Guid> unknown, DateTimeOffset now,
      CancellationToken cancellationToken) =>
    _recordUnableAsync("wh_origin_position_record_unable_twin_answers", originServiceId, unknown, now, cancellationToken);

  private async Task<IReadOnlySet<Guid>> _recordUnableAsync(string function, Guid originServiceId, IReadOnlyList<Guid> unknown,
      DateTimeOffset now, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(unknown);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT * FROM {_prefix}{function}($1, $2, $3)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown.ToArray() });
    command.Parameters.AddWithValue(now);
    var recorded = new HashSet<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      _ = recorded.Add(reader.GetGuid(0));
    }
    return recorded;
  }

  /// <summary>
  /// #3086: adds one positions answer's counts to its origin's recent sample (<c>wh_origin_position_record_answers</c>) and
  /// answers whether the origin answers unknown for nearly everything: at least <paramref name="minAnswers"/> recent
  /// answers, at least <paramref name="ratio"/> of them unknown.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="answered">The events the answer named.</param>
  /// <param name="unknown">How many of them it answered unknown.</param>
  /// <param name="minAnswers">The fewest recent answers the share is judged over.</param>
  /// <param name="ratio">The unknown share that judges the origin.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether the origin now answers unknown for nearly everything.</returns>
  /// <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:UnknownShare_IsJudgedOnlyPastTheMinimum_AndOverARecentSampleAsync</tests>
  public async Task<bool> RecordAnswersAsync(Guid originServiceId, int answered, int unknown, int minAnswers, double ratio,
      DateTimeOffset now, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_origin_position_record_answers($1, $2, $3, $4, $5, $6)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.AddWithValue(answered);
    command.Parameters.AddWithValue(unknown);
    command.Parameters.AddWithValue(minAnswers);
    command.Parameters.AddWithValue(ratio);
    command.Parameters.AddWithValue(now);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// #3086: the origins judged to answer unknown for nearly everything (<c>wh_origin_position_unknown_heavy</c>), each with
  /// its recent counts, since when, and whether this read is the first to report it (fleet-wide, once per judgment).
  /// </summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The origins, in id order.</returns>
  /// <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:CatchUp_AnOriginThatAnswersUnknownForNearlyEverything_DropsToTheOrdinaryRateAndIsReportedAsync</tests>
  public async Task<IReadOnlyList<UnknownHeavyOrigin>> UnknownHeavyAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, answered, unknown, heavy_since, first_report FROM {_prefix}wh_origin_position_unknown_heavy()", connection);
    var heavy = new List<UnknownHeavyOrigin>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      heavy.Add(new UnknownHeavyOrigin(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2),
        reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4)));
    }
    return heavy;
  }

  /// <summary>
  /// #3281: one batch of the pass that asks the children of an origin's twinned composites again
  /// (<c>wh_origin_position_twin_reask</c>), which the origin's first answer at
  /// <see cref="Whizbang.Core.Addressing.IntegrityCapability.SETS_ASIDE_LEGACY_TWINS"/> makes due. The answer only records
  /// the pass, so its cost does not grow with the unknown rows this service holds for the origin; each batch is its own
  /// statement, reads at most <paramref name="maxRows"/> of them past the origin's cursor, makes each child of a twinned
  /// composite among them due at once, and moves the cursor on. A batch that fails leaves the cursor where it was.
  /// </summary>
  /// <param name="maxRows">The most of the origin's unknown rows the batch reads; at least one is read.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the batch did, or null when no origin's pass is due.</returns>
  /// <docs>resilience/legacy-composite-children#the-re-ask-runs-in-bounded-batches</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.TwinReask.cs:AFirstAnswerAtTheTwinLevel_FromAnOriginWithMoreUnknownsThanATimeoutAllows_IsApplied_AndTheReaskFinishesInBoundedBatchesAsync</tests>
  public async Task<TwinnedChildReaskBatch?> AskTwinnedChildrenAgainAsync(int maxRows, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, rows_read, made_due, finished FROM {_prefix}wh_origin_position_twin_reask($1)", connection);
    command.Parameters.AddWithValue(maxRows);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new TwinnedChildReaskBatch(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetBoolean(3))
      : null;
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
    await using (var command = new WhizbangNpgsqlCommand(
      $"SELECT event_id, excluded, escalated FROM {_prefix}wh_origin_position_resolve_unknown($1, $2, $3, $4, $5)", connection, transaction)) {
      command.Parameters.AddWithValue(originServiceId);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown.ToArray() });
      command.Parameters.AddWithValue(answersBeforeResolution);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)serviceName ?? DBNull.Value });
      command.Parameters.AddWithValue(now);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        resolved.Add(new OriginPositionUnknownResolution(reader.GetGuid(0), reader.GetBoolean(1)) { Escalated = reader.GetBoolean(2) });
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
  /// <see cref="PositionsOfAsync(IReadOnlyList{Guid}, IMessageTypeCatalog?, IReadOnlyList{string}?, IReadOnlyList{HeldEvent}?, PostgresObjectArchiveStore?, CancellationToken)"/>).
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
    PositionsOfAsync(eventIds, catalog, askerRenderings, held: null, archive, cancellationToken);

  /// <summary>
  /// The origin's whole answer to a position ask: what its store and archive table say about each asked event
  /// (<c>wh_origin_positions_of</c>); for an asked id it does not know, the composite child a receiver derived that id for
  /// before #2266; and, for what is still unknown after that, not placed yet while <paramref name="archive"/> is reading back
  /// objects archived before it kept positions (#2863). The legacy match comes first: an event the origin holds under another
  /// id is placed now, not answered not placed yet until the read-back finishes.
  /// <para>
  /// From an asker that sends <paramref name="held"/> (#2962), the children under each composite prefix it holds are placed
  /// by their correspondence with this service's own copies there (<c>wh_legacy_child_copies</c>): the same count of the
  /// types the asker holds, the same type at every rank in ordinal order, each asker ordinal at or past the copy's and never
  /// falling back; each child then gets the copy of its rank. Anything less leaves the prefix unknown. From an asker that
  /// sends none, the pre-#2266 id is recomputed with <paramref name="catalog"/> and <paramref name="askerRenderings"/> as
  /// before (#2868).
  /// </para>
  /// </summary>
  /// <param name="eventIds">The asked events; at most <see cref="MAX_EVENTS_PER_ANSWER"/> are looked up.</param>
  /// <param name="catalog">This service's message types, or null.</param>
  /// <param name="askerRenderings">The asker's renderings of the types it asked about (<see cref="RequestOriginPositions.TypeRenderings"/>), or null.</param>
  /// <param name="held">What the asker holds under the prefixes of the asked ids answered unknown before (<see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>), or null.</param>
  /// <param name="archive">This service's object archive store, or null when it has none.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One lookup per distinct id looked up.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:PositionsOf_TheNullGapShape_PlacesEveryHeldChildAtItsOwnCopy_ByRankAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:PositionsOf_AReceiverMissingAChild_LeavesThePrefixUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildPositionSqlTests.Correspondence.cs:PositionsOf_WithoutAHeldSetTheAnswerIsAsBefore_AndWithOneTheCorrespondenceAloneDecidesAsync</tests>
  public async Task<IReadOnlyList<OriginPositionLookup>> PositionsOfAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog? catalog,
      IReadOnlyList<string>? askerRenderings, IReadOnlyList<HeldEvent>? held, PostgresObjectArchiveStore? archive,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    var lookups = await _storedPositionsAsync(eventIds, cancellationToken).ConfigureAwait(false);
    // #2962: an asker that sends what it holds is answered by correspondence alone. The #2868 hash names a lone match, which
    // has the same blind spot as a match by ordinal (the next sibling where the numberings differ), so it is not run for it.
    lookups = held is null
      ? await _placeLegacyChildrenAsync(lookups, catalog, askerRenderings, cancellationToken).ConfigureAwait(false)
      : await _placeByCorrespondenceAsync(lookups, held, cancellationToken).ConfigureAwait(false);
    return await _notPlacedYetWhileReadingBackAsync(lookups, archive, cancellationToken).ConfigureAwait(false);
  }

  // What the store and the archive table say about each asked event.
  private async Task<List<OriginPositionLookup>> _storedPositionsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_id, state, commit_sequence, tenant_scope, event_type, stream_id, slot_place, stream_version FROM {_prefix}wh_origin_positions_of($1)", connection);
    var asked = eventIds.Take(MAX_EVENTS_PER_ANSWER).ToArray();
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = asked });
    var lookups = new List<OriginPositionLookup>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      lookups.Add(new OriginPositionLookup(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetInt64(6)) {
        // #2994: the version it appended the event at, which the asker stores as the event's origin stream version.
        StreamVersion = reader.IsDBNull(7) ? null : reader.GetInt64(7),
      });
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

  // #2962: the unknown asked ids among what the asker holds are answered with the copies they correspond to by rank.
  private async Task<List<OriginPositionLookup>> _placeByCorrespondenceAsync(List<OriginPositionLookup> lookups,
      IReadOnlyList<HeldEvent> held, CancellationToken cancellationToken) {
    var heldIds = held.Select(h => h.EventId).ToHashSet();
    var unknown = lookups.Where(l => l.State == UNKNOWN && heldIds.Contains(l.EventId)).Select(l => l.EventId).ToArray();
    if (unknown.Length == 0) {
      return lookups;
    }
    var matches = LegacyCompositeChildIds.MatchByCorrespondence(unknown, held,
      await _legacyCopiesAsync(unknown, cancellationToken).ConfigureAwait(false));
    return await _answeredWithAsync(lookups, matches, cancellationToken).ConfigureAwait(false);
  }

  // #2962: the events this service wrote before the legacy boundary under each prefix of the given ids, read bounded.
  private async Task<List<LegacyChildCopy>> _legacyCopiesAsync(Guid[] unknown, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT prefix_of, event_id, event_type, state, commit_sequence, tenant_scope, stream_id, truncated FROM {_prefix}wh_legacy_child_copies($1, $2)",
      connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = unknown });
    command.Parameters.AddWithValue(MAX_COPIES_PER_PREFIX);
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
          places[child.EventId]) {
        // #2991: the id this service folds at that position, for the asker to fold the child under.
        OriginEventId = child.EventId,
      }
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
    await using var command = new WhizbangNpgsqlCommand(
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
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsTheAskersOwnRenderingOfTheAskedEventsTypesAsync</tests>
  public async Task<IReadOnlyList<string>> TypeRenderingsAsync(IReadOnlyList<Guid> eventIds, IMessageTypeCatalog catalog,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    ArgumentNullException.ThrowIfNull(catalog);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT DISTINCT es.event_type FROM {_prefix}wh_event_store es WHERE es.event_id = ANY($1)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    var render = LegacyCompositeChildIds.LegacyTypeNames(catalog);
    var renderings = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      if (render(reader.GetString(0)) is { } rendering) {
        renderings.Add(rendering);
      }
    }
    return renderings;
  }

  /// <summary>
  /// #2962: the asker's side. For the composite prefix (first 80 bits) of each of <paramref name="eventIds"/> that
  /// <paramref name="originServiceId"/> answered unknown before, every event held from that origin under the prefix, with
  /// the version-free type it is stored under (<c>wh_legacy_held_children</c>), sent with the position ask so the origin can
  /// place the composite's children by an exact correspondence. A prefix holding <see cref="MAX_HELD_PER_PREFIX"/> or more
  /// is left out and counted, and its children stay unknown.
  /// </summary>
  /// <param name="originServiceId">The origin asked.</param>
  /// <param name="eventIds">The events asked about.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The held events, and how many prefixes were left out at the bound.</returns>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_SendsEveryEventHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_AndLeavesOutAPrefixAtTheBoundAsync</tests>
  public Task<OriginPositionHeldSet> HeldUnderAskedPrefixesAsync(Guid originServiceId, IReadOnlyList<Guid> eventIds,
      CancellationToken cancellationToken) =>
    _heldSetAsync("wh_legacy_held_children", originServiceId, eventIds, cancellationToken);

  /// <summary>
  /// #3010: what this service holds from <paramref name="originServiceId"/> under the composite prefixes of the asked ids
  /// themselves (<c>wh_placed_child_held_set</c>), for a re-ask of children it holds already placed
  /// (<see cref="OriginPositionAsk.PlacementReask"/>); bounded per prefix as <see cref="HeldUnderAskedPrefixesAsync"/> is.
  /// </summary>
  /// <param name="originServiceId">The origin asked.</param>
  /// <param name="eventIds">The asked events.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The held events, and how many prefixes were left out as too large.</returns>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs</tests>
  public Task<OriginPositionHeldSet> HeldUnderPrefixesOfAsync(Guid originServiceId, IReadOnlyList<Guid> eventIds,
      CancellationToken cancellationToken) =>
    _heldSetAsync("wh_placed_child_held_set", originServiceId, eventIds, cancellationToken);

  private async Task<OriginPositionHeldSet> _heldSetAsync(string function, Guid originServiceId, IReadOnlyList<Guid> eventIds,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(eventIds);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_ids, event_types, truncated FROM {_prefix}{function}($1, $2, $3)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.ToArray() });
    command.Parameters.AddWithValue(MAX_HELD_PER_PREFIX);
    var held = new List<HeldEvent>();
    var leftOut = 0;
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      if (reader.GetBoolean(2)) {
        leftOut++;
        continue;
      }
      var ids = reader.GetFieldValue<Guid[]>(0);
      var types = reader.GetFieldValue<string[]>(1);
      held.AddRange(ids.Select((id, i) => new HeldEvent(id, EventTypeMatchingHelper.NormalizeTypeName(types[i]))));
    }
    return new OriginPositionHeldSet(held, leftOut);
  }

  // #2868: the events this service wrote under each unknown id's composite, before the legacy boundary.
  private async Task<List<LegacyChildCandidate>> _legacyCandidatesAsync(Guid[] unknown, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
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

  // One row of wh_origin_position_fill_plan: an event of the answering origin, with its origin stream version (#2800), so a
  // fill that lands where the version already placed the event changes nothing, and (#3216, 1513) the composite an event
  // without a position was expanded from, so a fill that lands where its composite already placed it changes nothing either.
  private static StoredStreamEvent _planned(NpgsqlDataReader reader, Guid origin) =>
    new(reader.GetGuid(1), reader.GetInt64(2), origin, reader.IsDBNull(3) ? 0 : reader.GetInt64(3)) {
      OriginStreamVersion = reader.IsDBNull(5) ? null : reader.GetInt64(5),
      CompositeId = reader.IsDBNull(6) ? null : reader.GetGuid(6),
    };

  /// <summary>
  /// The receiver's side: applies one origin's answer in one transaction. The streams the fill touches are locked and
  /// that origin's events of them read (<c>wh_origin_position_fill_plan</c>), with the cursors that read those streams and
  /// the event types each one's perspective handles (<c>wh_origin_position_fill_readers</c>). Each cursor whose own events'
  /// replay order the fill changes (<see cref="ReceivedStreamOrder.FirstSlotTheFillChanges"/>) is rewound from the first
  /// changed version (#2571); the positions are filled, NULL ones only, and the unknown answers recorded
  /// (<c>wh_fill_origin_positions</c>). #2991: the origin's id of each child it placed by correspondence is recorded in the
  /// same transaction, so a record never outlives its fill or the other way round.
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
    // #2994: whether a filled position reorders a stream is judged by the stream order rule in force.
    var rule = await StreamOrderGate.RuleAsync(connection, transaction, _prefix, cancellationToken).ConfigureAwait(false);
    var streams = new Dictionary<Guid, List<(StoredStreamEvent Event, string Type)>>();
    await using (var plan = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, event_id, version, origin_commit_sequence, event_type, origin_stream_version, composite_id FROM {_prefix}wh_origin_position_fill_plan($1, $2)",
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
      await using var readers = new WhizbangNpgsqlCommand(
        $"SELECT stream_id, perspective_name, event_types FROM {_prefix}wh_origin_position_fill_readers($1)", connection, transaction);
      readers.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = streams.Keys.ToArray() });
      await using var reader = await readers.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stream = reader.GetGuid(0);
        var types = reader.IsDBNull(2) ? null : reader.GetFieldValue<string[]>(2);
        if (ReceivedStreamOrder.FirstSlotTheFillChanges(_eventsRead(streams[stream], types), fills, rule) is StoredStreamEvent first) {
          rewinds.Add((stream, reader.GetString(1), first.EventId));
        }
      }
    }
    // #2591: each rewind starts no earlier than the reap floor; one with no floor is skipped and reported.
    var (floored, skipped) = await _reapFloorAsync(connection, transaction, rewinds, cancellationToken).ConfigureAwait(false);
    rewinds = floored;
    OriginPositionFillResult result;
    await using (var fill = new WhizbangNpgsqlCommand(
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
    await _recordOriginIdsAsync(connection, transaction, answer, fills, now, cancellationToken).ConfigureAwait(false);
    var givenBack = await _settlePlacedChildReasksAsync(connection, transaction, answer, now, cancellationToken).ConfigureAwait(false);
    result = result with {
      StreamVersionsFilled = await _fillStreamVersionsAsync(connection, transaction, answer, cancellationToken).ConfigureAwait(false),
      PlacedChildReasksGivenBack = givenBack,
      OriginLost = await _recordSurplusAnswersAsync(connection, transaction, answer, now, cancellationToken).ConfigureAwait(false),
    };
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return result;
  }

  /// <summary>
  /// #3010, #3087: what an answer settles of the placed-child re-asks. From an instance at the level that names composite
  /// child ids, its origin is recorded as naming them (so its placed children can be asked), and each placed child it
  /// answered under the request the child was asked under is not asked again (<c>wh_record_origin_answers_ids</c>). From an
  /// instance below that level the answer is not evidence: the asks it answered are given back and stay open
  /// (<c>wh_placed_child_reask_give_back</c>). Returns the re-asks given back. #3264: the level the answer came at is
  /// recorded with the origin.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
  private async Task<int> _settlePlacedChildReasksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OriginPositionsAnswer answer,
      DateTimeOffset now, CancellationToken cancellationToken) {
    if (answer.IntegrityLevel >= IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS) {
      await using var answersIds = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_record_origin_answers_ids($1, $2, $3, $4, $5)", connection, transaction);
      answersIds.Parameters.AddWithValue(answer.OriginServiceId);
      answersIds.Parameters.AddWithValue(now);
      answersIds.Parameters.Add(new NpgsqlParameter {
        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
        Value = answer.Positions.Select(p => p.EventId).Concat(answer.Unknown).ToArray(),
      });
      answersIds.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)answer.RequestId ?? DBNull.Value });
      // #3264: the level it answered at, as this release reads it; the first answer at the level that sets a legacy twin
      // aside asks every child under a twinned composite again at once.
      answersIds.Parameters.AddWithValue(IntegrityCapability.Negotiate(answer.IntegrityLevel));
      _ = await answersIds.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      return 0;
    }
    if (answer.RequestId is not Guid request) {
      return 0;
    }
    await using var giveBack = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_placed_child_reask_give_back($1, $2)", connection, transaction);
    giveBack.Parameters.AddWithValue(answer.OriginServiceId);
    giveBack.Parameters.AddWithValue(request);
    return (int)(await giveBack.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// #3266: records the answer's word on the surplus checks it names (<c>wh_origin_surplus_answer</c>), in the fill's
  /// transaction: an event the origin holds (a position, or not stamped yet) is confirmed held, and one it answered unknown is
  /// lost, but only from an instance at the level that names composite children's ids (#3087): below it an unknown is no
  /// evidence, and the check is asked again. Writes nothing for an answer that names no check. Returns the checks recorded lost.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  private async Task<int> _recordSurplusAnswersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OriginPositionsAnswer answer,
      DateTimeOffset now, CancellationToken cancellationToken) {
    var lost = answer.IntegrityLevel >= IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS ? answer.Unknown.ToArray() : [];
    await using var record = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_origin_surplus_answer($1, $2, $3, $4)", connection, transaction);
    record.Parameters.AddWithValue(answer.OriginServiceId);
    record.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      Value = answer.Positions.Select(p => p.EventId).Concat(answer.NotYetStamped).ToArray(),
    });
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = lost });
    record.Parameters.AddWithValue(now);
    return (int)(await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>
  /// #2991: records, in the fill's transaction, the origin's id of each child the answer placed by correspondence
  /// (<c>wh_record_placed_child_origin_ids</c>), so the windowed folds read the child under the id the origin folds. The
  /// event keeps the id it is held under. An answer that names no origin's id (an origin on an earlier release, or events
  /// asked by their own ids) records nothing and sends nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  private async Task _recordOriginIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OriginPositionsAnswer answer,
      Dictionary<Guid, long> fills, DateTimeOffset now, CancellationToken cancellationToken) {
    var originIds = new Dictionary<Guid, Guid>();
    foreach (var position in answer.Positions) {
      if (position.OriginEventId is Guid originId) {
        originIds[position.EventId] = originId;
      }
    }
    if (originIds.Count == 0) {
      return;
    }
    var eventIds = originIds.Keys.ToArray();
    await using var record = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_record_placed_child_origin_ids($1, $2, $3, $4, $5)", connection, transaction);
    record.Parameters.AddWithValue(answer.OriginServiceId);
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds });
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds.Select(id => originIds[id]).ToArray() });
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = eventIds.Select(id => fills[id]).ToArray() });
    record.Parameters.AddWithValue(now);
    _ = await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    // #3010: a stream recorded as a settled identity difference is compared again once its children's ids are recorded.
    await using var release = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_integrity_release_identity_rows($1, $2)", connection, transaction);
    release.Parameters.AddWithValue(answer.OriginServiceId);
    release.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = eventIds });
    _ = await release.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2994: writes the origin stream version each answered position carries on the event it names, where the event holds
  /// none (<c>wh_fill_origin_stream_versions</c>). An answer from an older origin carries none, and nothing is asked.
  /// </summary>
  private async Task<int> _fillStreamVersionsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, OriginPositionsAnswer answer, CancellationToken cancellationToken) {
    var versioned = answer.Positions.Where(p => p.StreamVersion is > 0).ToList();
    if (versioned.Count == 0) {
      return 0;
    }
    await using var fill = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_fill_origin_stream_versions($1, $2, $3)", connection, transaction);
    fill.Parameters.AddWithValue(answer.OriginServiceId);
    fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = versioned.Select(p => p.EventId).ToArray() });
    fill.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = versioned.Select(p => p.StreamVersion!.Value).ToArray() });
    return (int)(await fill.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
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
    await using var floor = new WhizbangNpgsqlCommand(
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

  /// <summary>
  /// #3015: per origin, the events escalated to an operator that are still unsettled: held without a position and not placed
  /// by verification (<c>wh_origin_positions_awaiting_operator</c>).
  /// </summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The count per origin; origins with none are left out.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:AwaitingOperator_CountsTheEscalatedEventsStillUnsettled_PerOriginAsync</tests>
  public async Task<IReadOnlyList<(Guid OriginServiceId, long Awaiting)>> AwaitingOperatorAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT origin_service_id, awaiting FROM {_prefix}wh_origin_positions_awaiting_operator()", connection);
    var counts = new List<(Guid, long)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      counts.Add((reader.GetGuid(0), reader.GetInt64(1)));
    }
    return counts;
  }

  /// <summary>
  /// #3070: per origin, the unresolved identity rows (<c>wh_integrity_identity_unresolved_by_origin</c>): composite children
  /// placed under their legacy ids whose origin ids the re-ask has not resolved yet, and whether the origin names ids.
  /// </summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One reading per origin holding such rows.</returns>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
  public async Task<IReadOnlyList<IdentityUnresolvedReading>> IdentityUnresolvedAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT origin_service_id, origin_service_name, names_ids, buckets, oldest_lost_at FROM {_prefix}wh_integrity_identity_unresolved_by_origin()",
      connection);
    var readings = new List<IdentityUnresolvedReading>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      readings.Add(new IdentityUnresolvedReading(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2),
        reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4)));
    }
    return readings;
  }

  /// <summary>Per origin, the eligible received events still held without a position (<c>wh_origin_positions_unfilled</c>).</summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The count per origin; origins with none are left out.</returns>
  public async Task<IReadOnlyList<(Guid OriginServiceId, long Unfilled)>> UnfilledAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT origin_service_id, unfilled FROM {_prefix}wh_origin_positions_unfilled()", connection);
    var counts = new List<(Guid, long)>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      counts.Add((reader.GetGuid(0), reader.GetInt64(1)));
    }
    return counts;
  }

  /// <summary>
  /// #3008 (F1): how many perspective cursors wait for a rewind, counted up to <paramref name="ceiling"/>: one bounded read
  /// of the flagged cursors' partial index (<c>idx_perspective_cursors_rewind_required</c>), never the cursor table.
  /// </summary>
  /// <param name="ceiling">The most rows counted; at least 1.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The flagged cursors, at most <paramref name="ceiling"/>.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_ACatchingUpCycle_KeepsToTheBaseBudget_WhileTheRewindsItCausedWaitAsync</tests>
  public async Task<long> PendingRewindsAsync(int ceiling, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT count(*) FROM (SELECT 1 FROM {_prefix}wh_perspective_cursors WHERE (status & 32) = 32 LIMIT @ceiling) flagged", connection);
    command.Parameters.AddWithValue(nameof(ceiling), ceiling);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}
