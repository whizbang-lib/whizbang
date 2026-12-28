// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// What the scheduled disposition of sealed streams reads and writes in the stream lifecycle ledger (#1734, WS-3 S5).
/// Both Postgres drivers register one; <see cref="StreamDispositionStep"/> is its caller.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs</tests>
public interface IStreamDispositionLedger {
  /// <summary>
  /// Keeps the connection this ledger, and an archive store on the same database, open from one call to the next in the
  /// calling flow, until the result is disposed (#3379). Without it, each call on the maintenance lane opens a session of its
  /// own, whose first call of a function also has to compile it. It holds no more connections than the calls use at once.
  /// The default keeps nothing.
  /// </summary>
  /// <returns>What ends it; dispose it in the flow that asked.</returns>
  /// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/LaneSessionReuseTests.cs:KeptOpen_TheLedgersCallsShareOneSession_AndItEndsWithTheRunAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:ALedgerThatSaysNothingOfSnapshotsOrRuns_NeedsNone_FindsNone_AndLetsATakenOneStandAsync</tests>
  IAsyncDisposable KeepConnectionOpen() => NothingKept.Instance;

  /// <summary>
  /// Tells the ledger which streams are runs, then corrects the rows of runs recorded as another type (#3359), a bounded
  /// number of batches a call. A corrected open stream is offered to no policy for a day, so one that an instance picked by
  /// its old type is not ended by it. Until a declaration has been stored, no stream is due and no policy picks one. Declarations
  /// are only ever added.
  /// </summary>
  /// <param name="runs">The run stream types and their closed claims (<see cref="Archival.RunStreamDeclarations.All"/>).</param>
  /// <param name="events">The other events a run's stream holds (<see cref="Archival.RunStreamDeclarations.Events"/>).</param>
  /// <param name="batchSize">The most rows one batch checks.</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many rows were checked; 0 once every row there was has been.</returns>
  /// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs</tests>
  Task<int> DeclareRunStreamsAsync(
    IReadOnlyList<Archival.RunStreamDeclaration> runs, IReadOnlyList<Archival.RunStreamEvent> events, int batchSize, DateTimeOffset now,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Schedules the sealed streams that have no disposition scheduled: due when their grace has passed, counted from the
  /// later of the seal and <paramref name="now"/>.
  /// </summary>
  /// <param name="grace">How long a sealed stream stays hot (<see cref="Archival.StreamLifecycleOptions.FinalizeGrace"/>).</param>
  /// <param name="limit">The most streams scheduled by one call.</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many streams were scheduled.</returns>
  Task<int> ScheduleAsync(TimeSpan grace, int limit, DateTimeOffset now, CancellationToken cancellationToken = default);

  /// <summary>The streams whose disposition is due at <paramref name="now"/>, oldest first, each with whether it can go.</summary>
  /// <param name="now">The host's clock.</param>
  /// <param name="limit">The most streams returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The due streams.</returns>
  Task<IReadOnlyList<DueStreamDisposition>> GetDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

  /// <summary>
  /// Counts the streams past their policy, or whose grace has passed, that the step has not reached (#3378), up to
  /// <paramref name="cap"/>: the ones <see cref="GetDueAsync"/> and <see cref="GetPolicyCandidatesAsync"/> would return at
  /// <paramref name="now"/> with no limit. A stream that was put off is not among them until its next try. Reads only, on the
  /// maintenance path. The default does not count.
  /// </summary>
  /// <param name="policies">The configured policies; empty when they are not evaluated.</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="cap">The most streams counted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The count, or null when this ledger does not count.</returns>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs</tests>
  Task<Observability.StreamDispositionBacklog?> GetBacklogAsync(
    IReadOnlyList<Archival.StreamEndOfLifePolicy> policies, DateTimeOffset now, int cap, CancellationToken cancellationToken = default) =>
    Task.FromResult<Observability.StreamDispositionBacklog?>(null);

  /// <summary>The perspective cursors on <paramref name="streamId"/>, where each final snapshot is taken.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One position per perspective.</returns>
  Task<IReadOnlyList<StreamCursorPosition>> GetCursorsAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>Moves the stream's disposition to <paramref name="due"/>, or clears it when <see langword="null"/>.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="due">When it is due next; null when it is done.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task SetDueAsync(Guid streamId, DateTimeOffset? due, CancellationToken cancellationToken = default);

  /// <summary>
  /// The open streams an end-of-life policy trigger picks at <paramref name="now"/> (#1740), least recently appended first,
  /// read from the lifecycle ledger alone: active, unsealed streams with no disposition scheduled, of a type in
  /// <paramref name="policies"/>, each with the first trigger it meets (idle, age, tenant byte cap, version cap). A stream of
  /// a run type (<see cref="Archival.StreamEndOfLifePolicy.ClosedClaimKeyPrefixes"/> not empty) meets the idle, age and tenant byte
  /// cap triggers, which end the whole stream, only once its closed claim exists (#2765).
  /// </summary>
  /// <param name="policies">The configured policies (<see cref="Archival.StreamLifecycleOptions.EndOfLifePolicies"/>).</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="limit">The most streams returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The picked streams.</returns>
  Task<IReadOnlyList<StreamPolicyCandidate>> GetPolicyCandidatesAsync(
    IReadOnlyList<Archival.StreamEndOfLifePolicy> policies, DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

  /// <summary>
  /// The run streams a whole-stream trigger would pick but for their missing closed claim (#3355), least recently appended
  /// first, each with what its own events say of its run: a run that finished before the framework took closed claims has
  /// none, and nothing takes one afterwards. Only a stream quiet for <paramref name="grace"/> is asked, and never one that is
  /// another type's run (#3359), which is corrected instead. By default none.
  /// </summary>
  /// <param name="policies">The configured policies; only those with a closed claim prefix and
  /// <see cref="Archival.StreamEndOfLifePolicy.RunEndings"/> are asked.</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="grace">How long a stream must have been quiet (<see cref="Archival.StreamLifecycleOptions.EndedRunGrace"/>).</param>
  /// <param name="limit">The most streams looked at; a closed run among them is not returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams.</returns>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EndedRunWithoutClaimSqlTests.cs</tests>
  Task<IReadOnlyList<UnclosedRun>> GetUnclosedRunsAsync(
    IReadOnlyList<Archival.StreamEndOfLifePolicy> policies, DateTimeOffset now, TimeSpan grace, int limit, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<UnclosedRun>>([]);

  /// <summary>Whether each stream can go now: the consumption gate and the destruction holds, as for a due stream (#1740).</summary>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each stream's readiness (<see cref="StreamDispositionReadiness.Ready"/>, <see cref="StreamDispositionReadiness.Blocked"/>
  /// or <see cref="StreamDispositionReadiness.Held"/>).</returns>
  Task<IReadOnlyDictionary<Guid, StreamDispositionReadiness>> GetReadinessAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default);

  /// <summary>
  /// Seals an open stream under its append lock, but only when its newest version is still
  /// <paramref name="lastVersion"/> (#1740): a stream appended to since a policy picked it is left open.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="lastVersion">The newest version the policy saw.</param>
  /// <param name="reason">The seal's reason.</param>
  /// <param name="now">The host's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when this call sealed it.</returns>
  Task<bool> SealIfUnchangedAsync(Guid streamId, long lastVersion, string reason, DateTimeOffset now, CancellationToken cancellationToken = default);

  /// <summary>Records that the stream's prefix through <paramref name="throughVersion"/> left the hot store (#1740, the version cap).</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="throughVersion">The last version removed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task SetTruncatedThroughAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default);

  /// <summary>
  /// The perspectives on <paramref name="streamId"/> with no snapshot above a cut through <paramref name="throughVersion"/>
  /// (#3357). A version cap takes those snapshots before it cuts, because an archiving cut refuses a prefix that holds a
  /// perspective's newest snapshot, and a stream nobody writes to never gets a newer one by itself. By default none.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="throughVersion">The last version the cut removes.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One entry per such perspective.</returns>
  /// <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:ASnapshotAboveTheCut_IsEnough_AndOneAtOrBelowIt_IsNotAsync</tests>
  Task<IReadOnlyList<PrefixCutSnapshot>> GetPrefixCutSnapshotsAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<PrefixCutSnapshot>>([]);

  /// <summary>
  /// Whether the snapshot just taken at the stream's newest event stands (#3357): it is removed when the stream was
  /// appended to since, because the row it was read from may already have held the new event. By default it stands.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="snapshotEventId">The event the snapshot was taken at.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>False when it was removed.</returns>
  /// <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:Keep_ASnapshotOfAStreamAppendedToSince_IsRemoved_AndOnlyThatOneAsync</tests>
  Task<bool> KeepPrefixCutSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, CancellationToken cancellationToken = default) =>
    Task.FromResult(true);
}

/// <summary>A perspective with no snapshot above a version-cap cut (#3357).</summary>
/// <param name="PerspectiveName">The perspective.</param>
/// <param name="SnapshotEventId">The event a snapshot of its row as it is now belongs to, the stream's newest; null while the
/// perspective is behind the stream, when its row is no snapshot of it.</param>
/// <param name="HoldsTheCut">Whether the prefix holds its newest snapshot, so the cut waits for a newer one. False when it has
/// no snapshot at all.</param>
/// <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
public sealed record PrefixCutSnapshot(string PerspectiveName, Guid? SnapshotEventId, bool HoldsTheCut);

/// <summary>Which end-of-life policy trigger picked a stream (#1740). The SQL answers with these numbers.</summary>
/// <docs>fundamentals/events/stream-end-of-life#policies</docs>
public enum StreamEndOfLifeTrigger {
  /// <summary>Nothing appended for the type's <c>IdleTtl</c>.</summary>
  IdleTtl = 1,

  /// <summary>The first append is older than the type's <c>MaxAge</c>.</summary>
  MaxAge = 2,

  /// <summary>The tenant's open streams of the type hold more than the type's <c>TenantByteCap</c>.</summary>
  TenantByteCap = 3,

  /// <summary>More hot versions than the type's <c>KeepTailVersions</c>.</summary>
  VersionCap = 4,
}

/// <summary>An open stream an end-of-life policy trigger picked (#1740).</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="StreamType">Its type, as the ledger records it.</param>
/// <param name="Trigger">The trigger that picked it.</param>
/// <param name="LastVersion">Its newest version when it was picked.</param>
/// <param name="ThroughVersion">For <see cref="StreamEndOfLifeTrigger.VersionCap"/>, the last version of the prefix that goes; otherwise null.</param>
/// <docs>fundamentals/events/stream-end-of-life#policies</docs>
public sealed record StreamPolicyCandidate(Guid StreamId, string StreamType, StreamEndOfLifeTrigger Trigger, long LastVersion, long? ThroughVersion);

/// <summary>What the events of a run stream with no closed claim say of its run (#3355). The SQL answers with these numbers.</summary>
/// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
public enum UnclosedRunState {
  /// <summary>The run ended, and nothing waits to be done on it: its policy may end its stream.</summary>
  Ended = 1,

  /// <summary>Nothing on the stream ends the run, or something opened it again since: it stays open, however old.</summary>
  Open = 2,

  /// <summary>The run ended, and a message of its stream is still waiting in the outbox or the inbox.</summary>
  WorkPending = 3,
}

/// <summary>A run stream a whole-stream trigger would pick but for its missing closed claim (#3355).</summary>
/// <param name="Stream">The stream and the trigger, as <see cref="IStreamDispositionLedger.GetPolicyCandidatesAsync"/> names one.</param>
/// <param name="State">What its events say of its run.</param>
/// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
public sealed record UnclosedRun(StreamPolicyCandidate Stream, UnclosedRunState State);

/// <summary>Whether a due stream's disposition can run now.</summary>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
public enum StreamDispositionReadiness {
  /// <summary>Every perspective has consumed the stream and no active destruction hold covers it.</summary>
  Ready = 0,

  /// <summary>A perspective has not processed an event of the stream (the consumption gate).</summary>
  Blocked = 1,

  /// <summary>An active destruction hold covers an event of the stream.</summary>
  Held = 2,

  /// <summary>The stream is no longer a sealed hot stream (it was archived already); only its schedule is left to clear.</summary>
  Done = 3,

  /// <summary>
  /// The stream waits for the replay of appends it was restored for (#2802): its restore request is open, or a dead letter
  /// it refused while archived is due or being replayed. It goes under its policy once they have landed.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#restore-requests</docs>
  AwaitingReplay = 4,
}

/// <summary>A stream whose disposition is due.</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="Readiness">Whether it can go now.</param>
/// <param name="StreamType">Its type, as the ledger records it (#1740: its declared action is the type's); null when unknown.</param>
/// <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
public sealed record DueStreamDisposition(Guid StreamId, StreamDispositionReadiness Readiness, string? StreamType = null);

/// <summary>Where a perspective's cursor stands on a stream.</summary>
/// <param name="PerspectiveName">The perspective.</param>
/// <param name="LastEventId">The last event it applied; null when it has applied none.</param>
/// <docs>fundamentals/events/stream-end-of-life#the-final-snapshot</docs>
public sealed record StreamCursorPosition(string PerspectiveName, Guid? LastEventId);

/// <summary>A ledger that keeps no connection between its calls: disposing it does nothing.</summary>
internal sealed class NothingKept : IAsyncDisposable {
  public static NothingKept Instance { get; } = new();

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
