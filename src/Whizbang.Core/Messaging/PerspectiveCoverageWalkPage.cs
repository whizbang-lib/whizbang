// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// What bounds the coverage walk (#3349): how much of the store one statement reads, how many statements of it a service
/// runs at once across its instances, and how a walk gives way to another. Read from
/// <see cref="StreamIntegrityOptions"/> with <see cref="From"/>; the defaults are the options' own.
/// </summary>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs:TheLimits_AreReadFromTheOptions_AndNeverBelowOneAsync</tests>
public sealed record CoverageWalkLimits {
  /// <summary>The streams one statement visits (<see cref="StreamIntegrityOptions.MaxCoverageWalkStreamsPerQuery"/>).</summary>
  public int StreamsPerQuery { get; init; } = StreamIntegrityOptions.DEFAULT_COVERAGE_WALK_STREAMS_PER_QUERY;

  /// <summary>The events one statement reads (<see cref="StreamIntegrityOptions.MaxCoverageWalkEventsPerQuery"/>).</summary>
  public int EventsPerQuery { get; init; } = StreamIntegrityOptions.DEFAULT_COVERAGE_WALK_EVENTS_PER_QUERY;

  /// <summary>The walks of one service running a statement at once (<see cref="StreamIntegrityOptions.MaxConcurrentCoverageWalks"/>).</summary>
  public int MaxConcurrent { get; init; } = StreamIntegrityOptions.DEFAULT_CONCURRENT_COVERAGE_WALKS;

  /// <summary>The statements a walk runs before it rests (<see cref="StreamIntegrityOptions.CoverageWalkQueriesPerTurn"/>).</summary>
  public int QueriesPerTurn { get; init; } = StreamIntegrityOptions.DEFAULT_COVERAGE_WALK_QUERIES_PER_TURN;

  /// <summary>How long a walk rests, and how long a refused one waits (<see cref="StreamIntegrityOptions.CoverageWalkTurnWait"/>).</summary>
  public TimeSpan TurnWait { get; init; } = StreamIntegrityOptions.DefaultCoverageWalkTurnWait;

  /// <summary>
  /// How long the walk may go on (#3382), or null for a walk that runs until its report cap fills or the store ends. Not
  /// read by <see cref="From"/>: only the audit's walk has one (<see cref="StreamIntegrityOptions.CoverageWalkBudgetPerAudit"/>).
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs:AWalkWhoseBudgetIsSpent_EndsWithWhatItFound_AndWhereItStoppedAsync</tests>
  public TimeSpan? Budget { get; init; }

  /// <summary>The limits <paramref name="options"/> configures; a count below one is read as one.</summary>
  /// <param name="options">The integrity options.</param>
  /// <returns>The limits.</returns>
  public static CoverageWalkLimits From(StreamIntegrityOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    return new CoverageWalkLimits {
      StreamsPerQuery = Math.Max(1, options.MaxCoverageWalkStreamsPerQuery),
      EventsPerQuery = Math.Max(1, options.MaxCoverageWalkEventsPerQuery),
      MaxConcurrent = Math.Max(1, options.MaxConcurrentCoverageWalks),
      QueriesPerTurn = Math.Max(1, options.CoverageWalkQueriesPerTurn),
      TurnWait = options.CoverageWalkTurnWait,
    };
  }
}

/// <summary>One statement of the coverage walk (#3349), asked with <see cref="IWorkCoordinator.ReadCoverageWalkPageAsync"/>.</summary>
/// <param name="SettleWindow">Only events older than this count.</param>
/// <param name="MaxGaps">The most gaps the statement returns.</param>
/// <param name="After">The gap to start after, or null to start from the beginning; read only when <paramref name="From"/> is null.</param>
/// <param name="From">The position an earlier statement of the same walk ended at, or null for the walk's first.</param>
/// <param name="Limits">What bounds the statement.</param>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
public sealed record CoverageWalkQuery(
  TimeSpan SettleWindow, int MaxGaps, PerspectiveCoverageGap? After, CoverageWalkPosition? From, CoverageWalkLimits Limits) {
  /// <summary>The streams to walk instead of the whole store (#3496), at most <see cref="CoverageWalkLimits.StreamsPerQuery"/>
  /// of them; null for the store.</summary>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  public IReadOnlyList<Guid>? Streams { get; init; }

  /// <summary>
  /// The coverage mark (#3496), for a walk whose findings are kept: the page then also names the pairs that wait for an event
  /// at or below it, and how many events it read. Null for a walk that wants only the gaps.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  public long? JudgedThrough { get; init; }
}

/// <summary>
/// Where a statement of the coverage walk ended (#3349): at the start of a stream, or inside one that holds more events
/// than a statement reads. Inside a stream it carries what the statements so far found there, so the stream is judged
/// once, over all its events, by the statement that reads its last one.
/// </summary>
/// <param name="StreamId">The stream the next statement starts in.</param>
/// <param name="AfterVersion">The version of the last event read in the stream, or null when none was.</param>
/// <param name="AfterPerspective">On that stream, only the perspectives ordered after this name are reported; empty for all.</param>
/// <param name="Held">What the statements so far found in the stream, per event type.</param>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
public sealed record CoverageWalkPosition(
  Guid StreamId, int? AfterVersion, string AfterPerspective, IReadOnlyList<CoverageWalkHeldType> Held);

/// <summary>The events of one type a perspective may owe a row, found so far in a stream the walk is inside of (#3349).</summary>
/// <param name="EventType">The event type.</param>
/// <param name="EventCount">How many were found.</param>
/// <param name="FoldsThrough">The highest commit sequence among them.</param>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
public sealed record CoverageWalkHeldType(string EventType, long EventCount, long FoldsThrough);

/// <summary>What one statement of the coverage walk answered (#3349).</summary>
/// <param name="Gaps">The gaps it found, ordered by stream then perspective.</param>
/// <param name="Next">Where the next statement starts, or null when the walk reached the end of the store.</param>
/// <param name="Refused">True when the statement read nothing, because the service already runs as many walks as it may.</param>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
public sealed record CoverageWalkPage(IReadOnlyList<PerspectiveCoverageGap> Gaps, CoverageWalkPosition? Next, bool Refused = false) {
  /// <summary>The pairs that wait for an event at or below <see cref="CoverageWalkQuery.JudgedThrough"/> (#3496): it is not
  /// settled, or its work is still pending. Empty without a mark.</summary>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  public IReadOnlyList<CoverageWaitingPair> Waiting { get; init; } = [];

  /// <summary>The events the statement read (#3496); 0 without a mark.</summary>
  /// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
  public int EventsRead { get; init; }
}
