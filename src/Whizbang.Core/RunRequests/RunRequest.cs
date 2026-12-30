// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.RunRequests;

/// <summary>
/// The kinds of on-demand run the framework itself registers (#3290). A kind is a registered name, not an enum, so a
/// later kind (an application's own, #3291) needs no new table and no new type: it is one more name in
/// <c>wh_run_requests.kind</c>.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs</tests>
public static class RunRequestKinds {
  /// <summary>The maintenance cycle: its built-in tasks and the registered maintenance steps, by name.</summary>
  public const string MAINTENANCE = "maintenance";

  /// <summary>An integrity check or worker pass, by name (checkpoint, deep audit and the rest).</summary>
  public const string INTEGRITY = "integrity";

  /// <summary>One pass of another timed worker, by name (dead-letter recovery, retention sweeps and the rest).</summary>
  public const string WORKER = "worker";
}

/// <summary>Where a run request is in its life (#3290). Stored as its name in <c>wh_run_requests.status</c>.</summary>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public enum RunRequestStatus {
  /// <summary>Recorded, waiting for the duty holder's next tick (or, for a request that waits for the idle gate, for a pass the gate admits).</summary>
  Pending = 0,

  /// <summary>Claimed by the duty holder, under a lease; another instance reclaims it once the lease has lapsed.</summary>
  Running = 1,

  /// <summary>Every task it named ran, or was skipped by its own precondition.</summary>
  Done = 2,

  /// <summary>At least one task it named failed; the others still ran, and each task's outcome is recorded.</summary>
  Failed = 3,

  /// <summary>Not run: refused on receipt (unknown name, paused service, authorization) or by every task's own refusal.</summary>
  Refused = 4,
}

/// <summary>How one task of a run request ended (#3290).</summary>
/// <docs>operations/infrastructure/run-on-demand#reporting-back</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestExecutorTests.cs</tests>
public enum RunTaskOutcome {
  /// <summary>The task ran.</summary>
  Ran = 0,

  /// <summary>The task threw; its detail is the error. The request's other tasks still ran.</summary>
  Failed = 1,

  /// <summary>The task did not run, by a precondition of its own (a check that is off, a heavy step deferred).</summary>
  Skipped = 2,

  /// <summary>The task refused to run now (a table rewrite outside the maintenance window).</summary>
  Refused = 3,
}

/// <summary>What one task of a run request did (#3290): recorded on the request's row and carried by the completion event.</summary>
/// <param name="Name">The task's name, as the request named it.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="DurationMs">How long it took, in milliseconds.</param>
/// <param name="Detail">Why it was skipped or refused, or the error it failed with; null when it ran.</param>
/// <docs>operations/infrastructure/run-on-demand#reporting-back</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestExecutorTests.cs</tests>
public sealed record RunTaskResult(string Name, RunTaskOutcome Outcome, long DurationMs, string? Detail = null);

/// <summary>
/// One on-demand run (#3290), as <c>wh_run_requests</c> holds it: what was asked, by whom and why, and where it is.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public sealed record RunRequest {
  /// <summary>The request's id: the command's request id when it names one, otherwise its message id.</summary>
  public required Guid RequestId { get; init; }

  /// <summary>The registered kind (<see cref="RunRequestKinds"/>).</summary>
  public required string Kind { get; init; }

  /// <summary>The duty role whose holder runs it (the maintainer duty today).</summary>
  public required string TargetRole { get; init; }

  /// <summary>The names it runs, sorted; empty for every name of its kind.</summary>
  public IReadOnlyList<string> Targets { get; init; } = [];

  /// <summary>The origin service an integrity check is limited to, or null for every origin.</summary>
  public Guid? OriginServiceId { get; init; }

  /// <summary>Whether a maintenance request passes over the idle gate.</summary>
  public bool SkipIdleGate { get; init; }

  /// <summary>Whether it is claimed only in a pass the idle gate admits (a maintenance request that does not pass over it).</summary>
  public bool WaitsForIdleGate { get; init; }

  /// <summary>Whether the run publishes <see cref="RunRequestCompleted"/> when it ends.</summary>
  public bool ReportBack { get; init; }

  /// <summary>Why it was asked for.</summary>
  public string? Reason { get; init; }

  /// <summary>Who asked.</summary>
  public string? RequestedBy { get; init; }

  /// <summary>When the receiving instance recorded it.</summary>
  public DateTimeOffset RequestedAt { get; init; }

  /// <summary>Where it is.</summary>
  public RunRequestStatus Status { get; init; }

  /// <summary>The open request this one coalesced with, or null for a request that runs on its own.</summary>
  public Guid? CoalescedInto { get; init; }

  /// <summary>The instance running it (or that ran it).</summary>
  public Guid? ClaimedBy { get; init; }

  /// <summary>Until when its claim holds; past it, another instance may reclaim it.</summary>
  public DateTimeOffset? LeaseUntil { get; init; }

  /// <summary>When its current run started.</summary>
  public DateTimeOffset? StartedAt { get; init; }

  /// <summary>When it ended.</summary>
  public DateTimeOffset? CompletedAt { get; init; }

  /// <summary>Each task's outcome, once it ended.</summary>
  public IReadOnlyList<RunTaskResult> Results { get; init; } = [];

  /// <summary>Why it was refused or failed as a whole; null otherwise.</summary>
  public string? Error { get; init; }
}

/// <summary>A run request as the receiving instance records it (#3290).</summary>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs</tests>
public sealed record RunRequestSubmission {
  /// <summary>The request's id; a second submission under the same id is the same request.</summary>
  public required Guid RequestId { get; init; }

  /// <summary>The registered kind.</summary>
  public required string Kind { get; init; }

  /// <summary>The duty role whose holder runs it.</summary>
  public string TargetRole { get; init; } = Startup.StartupDuties.MAINTAINER;

  /// <summary>The names to run; empty for every name of the kind.</summary>
  public IReadOnlyList<string> Targets { get; init; } = [];

  /// <summary>The origin service an integrity check is limited to.</summary>
  public Guid? OriginServiceId { get; init; }

  /// <summary>Whether a maintenance request passes over the idle gate.</summary>
  public bool SkipIdleGate { get; init; }

  /// <summary>Whether the completion event is published.</summary>
  public bool ReportBack { get; init; }

  /// <summary>Why it is asked for.</summary>
  public string? Reason { get; init; }

  /// <summary>Who asked.</summary>
  public string? RequestedBy { get; init; }

  /// <summary>
  /// Set by the intake: the request is recorded as <see cref="RunRequestStatus.Refused"/> with this reason instead of
  /// waiting to run.
  /// </summary>
  public string? RefusedBecause { get; init; }

  /// <summary>Set by the intake: whether it is claimed only in a pass the idle gate admits.</summary>
  public bool WaitsForIdleGate { get; init; }
}

/// <summary>What recording a submission did (#3290).</summary>
/// <param name="Request">The request as stored: the one just recorded, or the one already recorded under its id.</param>
/// <param name="Recorded">False when a request under this id was already recorded (a redelivered command).</param>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public sealed record RunRequestSubmitted(RunRequest Request, bool Recorded);

/// <summary>A claim of the run requests a duty holder runs now (#3290).</summary>
/// <param name="Owner">The claiming instance.</param>
/// <param name="TargetRole">The duty role it holds.</param>
/// <param name="WaitingForIdleGate">
/// False on every tick (the requests that run now); true in a pass the idle gate admitted (the maintenance requests that
/// wait for it).
/// </param>
/// <param name="Now">The claim time.</param>
/// <param name="Lease">How long the claim holds before another instance may reclaim it.</param>
/// <param name="MaxRequests">The most requests one claim takes.</param>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public sealed record RunRequestClaim(
    Guid Owner, string TargetRole, bool WaitingForIdleGate, DateTimeOffset Now, TimeSpan Lease, int MaxRequests);

/// <summary>The end of a claimed run request (#3290).</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Owner">The instance that claimed it; a request another instance has since reclaimed is left alone.</param>
/// <param name="Status">Done, Failed or Refused.</param>
/// <param name="Results">Each task's outcome.</param>
/// <param name="Error">Why it failed or was refused as a whole, or null.</param>
/// <param name="Now">When it ended.</param>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public sealed record RunRequestCompletion(
    Guid RequestId, Guid Owner, RunRequestStatus Status, IReadOnlyList<RunTaskResult> Results, string? Error, DateTimeOffset Now);

/// <summary>
/// Where run requests are kept (#3290): <c>wh_run_requests</c> on the Postgres drivers, which register it. A host with no
/// store registered has no on-demand runs: the commands are refused by name.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs</tests>
public interface IRunRequestStore {
  /// <summary>
  /// Records a request: once per id (a redelivered command finds the row already there), coalesced with an open request
  /// for the same work, or recorded refused when the submission carries a refusal.
  /// </summary>
  /// <param name="submission">The request.</param>
  /// <param name="now">The receiving instance's time.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stored request and whether this call recorded it.</returns>
  Task<RunRequestSubmitted> SubmitAsync(RunRequestSubmission submission, DateTimeOffset now, CancellationToken cancellationToken);

  /// <summary>
  /// Claims the open requests for <see cref="RunRequestClaim.TargetRole"/>, oldest first: those pending, and those running
  /// under a lease that has lapsed (their holder died). The requests coalesced with each move with it.
  /// </summary>
  /// <param name="claim">What to claim.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The claimed requests.</returns>
  Task<IReadOnlyList<RunRequest>> ClaimAsync(RunRequestClaim claim, CancellationToken cancellationToken);

  /// <summary>Whether a request is waiting to be claimed under <paramref name="waitingForIdleGate"/>.</summary>
  /// <param name="targetRole">The duty role.</param>
  /// <param name="waitingForIdleGate">Which requests.</param>
  /// <param name="now">The time a lapsed lease is judged by.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether one is waiting.</returns>
  Task<bool> AnyWaitingAsync(string targetRole, bool waitingForIdleGate, DateTimeOffset now, CancellationToken cancellationToken);

  /// <summary>Extends a claim the owner still holds.</summary>
  /// <param name="requestId">The request.</param>
  /// <param name="owner">The claiming instance.</param>
  /// <param name="leaseUntil">The new end of the lease.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>False when the owner no longer holds it.</returns>
  Task<bool> RenewLeaseAsync(Guid requestId, Guid owner, DateTimeOffset leaseUntil, CancellationToken cancellationToken);

  /// <summary>
  /// Records the end of a claimed request and of every request coalesced with it, unless another instance has since
  /// reclaimed it.
  /// </summary>
  /// <param name="completion">The end.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Every request that ended: the claimed one and those coalesced with it; empty when it was reclaimed.</returns>
  Task<IReadOnlyList<RunRequest>> CompleteAsync(RunRequestCompletion completion, CancellationToken cancellationToken);

  /// <summary>Reads one request.</summary>
  /// <param name="requestId">The request.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The request, or null when none is recorded under the id (or it has rolled off).</returns>
  Task<RunRequest?> GetAsync(Guid requestId, CancellationToken cancellationToken);
}
