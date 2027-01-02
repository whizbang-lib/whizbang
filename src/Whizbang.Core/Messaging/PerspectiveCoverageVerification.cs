// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// What the perspective coverage audit keeps in the service's database (#3496), so an audit reads what changed and not the
/// whole store: a mark on the commit sequence below which every event is judged, the open list of the pairs it is not done
/// with, and the full pass over the store that runs in the background. A store that keeps none answers null from
/// <see cref="IWorkCoordinator.CoverageVerification"/>, and the audit walks the whole store.
/// </summary>
/// <remarks>
/// Every method is one transaction. The mark never passes an event whose uncovered pairs are not on the open list, and the
/// full pass never passes a page whose findings are not, so an audit may stop anywhere and another may go on from there.
/// </remarks>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs</tests>
public interface IPerspectiveCoverageVerification {
  /// <summary>
  /// Opens an audit: starts the verification on the first one, and a full pass when one is due or asked for.
  /// </summary>
  /// <param name="request">When a pass is due, and whether one is asked for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Where the verification stands; null while it cannot start yet, because a transaction in progress could still
  /// change what it starts from.</returns>
  /// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
  Task<CoverageVerificationState?> OpenAsync(CoverageVerificationRequest request, CancellationToken cancellationToken = default);

  /// <summary>Judges one page of the events above the mark, lists the pairs no cursor covers, and moves the mark past it.</summary>
  /// <param name="settleWindow">The mark stops below the first event younger than this.</param>
  /// <param name="maxEvents">The most events to read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it read.</returns>
  /// <docs>resilience/stream-integrity#the-coverage-mark</docs>
  Task<CoverageIntake> TakeNewEventsAsync(TimeSpan settleWindow, int maxEvents, CancellationToken cancellationToken = default);

  /// <summary>Reads one page of the open list in stream order; the pairs that have a cursor by now leave the list first.</summary>
  /// <param name="fromStream">The stream to start at, itself included.</param>
  /// <param name="maxStreams">The most streams to read the pairs of.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pairs, and where the next page starts.</returns>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  Task<CoverageListing> ReadListedAsync(Guid fromStream, int maxStreams, CancellationToken cancellationToken = default);

  /// <summary>
  /// Records what the listed pairs were judged to be. A judged pair that is neither a gap nor waiting leaves the list,
  /// unless it was listed again since <paramref name="judged"/> was read.
  /// </summary>
  /// <param name="findings">The gaps and the waiting pairs found.</param>
  /// <param name="judged">The listed pairs that were judged.</param>
  /// <param name="now">The time of the judgement.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The record.</returns>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  Task SettleAsync(
    CoverageFindings findings, IReadOnlyList<CoverageListedPair> judged, DateTimeOffset now, CancellationToken cancellationToken = default);

  /// <summary>Records one page of the full pass: what it found goes on the open list and the pass moves past it.</summary>
  /// <param name="readAtStep">The step of the pass the page was read at.</param>
  /// <param name="page">The page.</param>
  /// <param name="now">The time the page was read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Where the pass goes on from.</returns>
  /// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
  Task<CoveragePassStep> RecordPassPageAsync(
    long readAtStep, CoverageWalkPage page, DateTimeOffset now, CancellationToken cancellationToken = default);

  /// <summary>What is verified, what is open and how far the full pass is.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The status; null before the first audit.</returns>
  /// <docs>resilience/stream-integrity#what-the-coverage-audit-reports</docs>
  Task<CoverageVerificationStatus?> ReadStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>How an audit opens the coverage verification (#3496).</summary>
/// <param name="Now">The audit's time.</param>
/// <param name="Period">How long after one full pass began the next is due.</param>
/// <param name="Grace">How much earlier than that an audit may begin it, since audits are not on the second.</param>
/// <param name="FullPassNow">True to run a full pass at once, whenever the last one was.</param>
/// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
public sealed record CoverageVerificationRequest(DateTimeOffset Now, TimeSpan Period, TimeSpan Grace, bool FullPassNow);

/// <summary>Where the coverage verification stands when an audit opens it (#3496).</summary>
/// <param name="JudgedThrough">The mark: every event at or below this commit sequence is judged.</param>
/// <param name="Pass">The full pass under way; null when none is.</param>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
public sealed record CoverageVerificationState(long JudgedThrough, CoveragePass? Pass);

/// <summary>The full pass over the store that is under way (#3496).</summary>
/// <param name="Step">Counts the pages recorded; a page counts only at the step it was read at.</param>
/// <param name="StartedAt">When the pass began.</param>
/// <param name="Urgent">True when it runs as fast as the audit's budget lets it: the first pass, or one asked for.</param>
/// <param name="Position">Where it goes on from.</param>
/// <param name="EventsRead">The events it has read.</param>
/// <param name="EstimatedEvents">The events the store holds, as the database estimates them; 0 when it has no estimate.</param>
/// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
public sealed record CoveragePass(
  long Step, DateTimeOffset StartedAt, bool Urgent, CoverageWalkPosition Position, long EventsRead, long EstimatedEvents);

/// <summary>What one page of new events came to (#3496).</summary>
/// <param name="EventsRead">The events read.</param>
/// <param name="PairsListed">The uncovered pairs put on the open list.</param>
/// <param name="JudgedThrough">The mark after it.</param>
/// <param name="More">True when more events can be judged now.</param>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
public sealed record CoverageIntake(int EventsRead, int PairsListed, long JudgedThrough, bool More);

/// <summary>A pair on the open list (#3496).</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="PerspectiveName">The perspective; empty for every perspective of the stream.</param>
/// <param name="Mark">Changes each time the pair is listed, so a judgement removes only the listing it judged.</param>
/// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
public sealed record CoverageListedPair(Guid StreamId, string PerspectiveName, long Mark);

/// <summary>One page of the open list (#3496).</summary>
/// <param name="Pairs">The pairs, ordered by stream.</param>
/// <param name="NextStream">The stream the next page starts at, or null at the end of the list.</param>
/// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
public sealed record CoverageListing(IReadOnlyList<CoverageListedPair> Pairs, Guid? NextStream);

/// <summary>A pair that is no gap yet, and can become one without a new event (#3496): its work is still pending.</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="PerspectiveName">The perspective.</param>
/// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
public sealed record CoverageWaitingPair(Guid StreamId, string PerspectiveName);

/// <summary>What a page of pairs was judged to be (#3496).</summary>
/// <param name="Gaps">The pairs that are gaps.</param>
/// <param name="Waiting">The pairs that wait; one that is in <paramref name="Gaps"/> too is a gap.</param>
/// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
public sealed record CoverageFindings(IReadOnlyList<PerspectiveCoverageGap> Gaps, IReadOnlyList<CoverageWaitingPair> Waiting);

/// <summary>What recording a page of the full pass came to (#3496).</summary>
/// <param name="Recorded">False when the pass had moved on without this page: another instance recorded it, or the pass
/// began again. What the page found is on the open list all the same.</param>
/// <param name="Completed">True when the page ended the pass.</param>
/// <param name="Step">The step of the next page.</param>
/// <param name="Position">Where the next page starts.</param>
/// <param name="PairsFound">The gaps the pass has found so far.</param>
/// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
public sealed record CoveragePassStep(bool Recorded, bool Completed, long Step, CoverageWalkPosition Position, long PairsFound);

/// <summary>What the coverage audit has verified, what is open and how far the full pass is (#3496).</summary>
/// <docs>resilience/stream-integrity#what-the-coverage-audit-reports</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/PerspectiveCoverageVerificationStatusTests.cs</tests>
public sealed record CoverageVerificationStatus {
  /// <summary>The mark: every event at or below this commit sequence is judged. Null while the first audit waits to start.</summary>
  public long? JudgedThrough { get; init; }

  /// <summary>The distinct streams with a gap on the open list.</summary>
  public long GapStreams { get; init; }

  /// <summary>The gaps on the open list, one per stream and perspective.</summary>
  public long GapPairs { get; init; }

  /// <summary>The pairs on the open list that wait to be judged or for pending work.</summary>
  public long WaitingPairs { get; init; }

  /// <summary>When the full pass under way began; null when none is.</summary>
  public DateTimeOffset? PassStartedAt { get; init; }

  /// <summary>True when the pass under way is the first one, or one that was asked for.</summary>
  public bool PassUrgent { get; init; }

  /// <summary>The events the pass under way, or the last one, has read.</summary>
  public long PassEvents { get; init; }

  /// <summary>The events the store holds, as the database estimates them; 0 when it has no estimate.</summary>
  public long EstimatedEvents { get; init; }

  /// <summary>When the last full pass completed; null when none has.</summary>
  public DateTimeOffset? LastPassCompletedAt { get; init; }

  /// <summary>The gaps the last completed pass found; null when none has completed.</summary>
  public long? LastPassPairsFound { get; init; }

  /// <summary>When a full pass last completed without finding a gap; null when none has.</summary>
  public DateTimeOffset? LastCleanPassAt { get; init; }

  /// <summary>The asks for a full pass that none has taken yet.</summary>
  public long RequestsPending { get; init; }

  /// <summary>
  /// True when the whole store has been read since the last change that could open a gap anywhere in it: a full pass has
  /// completed, and none is asked for. Until then <see cref="GapStreams"/> is a floor, and the service is not verified.
  /// </summary>
  public bool WholeStoreRead => LastPassCompletedAt is not null && !PassUrgent && RequestsPending == 0;

  /// <summary>How far the pass under way is, in percent of the estimated store, at most 99 until it completes; null when no
  /// pass is under way or the database has no estimate.</summary>
  public int? PassPercent =>
    PassStartedAt is null || EstimatedEvents <= 0 ? null : (int)Math.Min(99, PassEvents * 100 / EstimatedEvents);

  /// <summary>By how much the pass under way has run over <paramref name="period"/> at <paramref name="now"/>; zero when it has not.</summary>
  /// <param name="period">The configured period of a full pass.</param>
  /// <param name="now">The time to measure at.</param>
  /// <returns>The time over the period.</returns>
  public TimeSpan PassOverdueBy(TimeSpan period, DateTimeOffset now) =>
    PassStartedAt is { } started && now - started > period ? now - started - period : TimeSpan.Zero;

  /// <summary>One sentence for a log line or a report: what is verified, what is open and how far the full pass is.</summary>
  /// <returns>The sentence, without a final period.</returns>
  public override string ToString() {
    var verified = (WholeStoreRead, JudgedThrough) switch {
      (true, { } mark) => _invariant($"verified through commit sequence {mark}, the whole store last read by {LastPassCompletedAt:u}"),
      (false, { } mark) => _invariant($"NOT verified yet: new events are judged through commit sequence {mark}, and a full pass has still to read the store"),
      _ => "NOT verified yet: the first audit waits to start",
    };
    var pass = PassStartedAt is null
      ? "no full pass under way"
      : _invariant($"a full pass began {PassStartedAt:u} and has read {PassEvents} event(s){_percent()}");
    return _invariant($"perspective coverage is {verified}; {GapPairs} open gap(s) on {GapStreams} stream(s), {WaitingPairs} pair(s) waiting; {pass}");
  }

  private string _percent() => PassPercent is { } percent ? _invariant($", about {percent}% of the store") : "";

  private static string _invariant(FormattableString text) => FormattableString.Invariant(text);
}
