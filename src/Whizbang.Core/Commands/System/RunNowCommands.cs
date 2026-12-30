// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;

namespace Whizbang.Core.Commands.System;

/// <summary>
/// What every on-demand run command carries (#3290): who asked and why, whether the run reports back, and an optional
/// request id to wait on.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#the-commands</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
public interface IRunNowCommand : ICommand, IControlPlaneMessage {
  /// <summary>
  /// The request's id, to find its row and its completion event by. Null (the default) keys the request by the command's
  /// message id, so a redelivered command is one request either way.
  /// </summary>
  Guid? RequestId { get; }

  /// <summary>Whether the run publishes <see cref="RunRequestCompleted"/> when it ends. Default false.</summary>
  bool ReportBack { get; }

  /// <summary>Why the run is asked for; recorded on the request.</summary>
  string? Reason { get; }

  /// <summary>Who asks; recorded on the request.</summary>
  string? RequestedBy { get; }

  /// <summary>The request this command records, under <paramref name="requestId"/>.</summary>
  /// <param name="requestId">The request's id.</param>
  /// <returns>The submission.</returns>
  RunRequestSubmission ToSubmission(Guid requestId);
}

/// <summary>
/// Runs the maintenance cycle's tasks and registered steps now (#3290), on the instance holding the maintainer duty.
/// </summary>
/// <remarks>
/// <para>
/// The names are read from what is registered: the cycle's built-in task names (<c>perform_maintenance</c>,
/// <c>operational_retention</c> and the rest) and each <see cref="Workers.IMaintenanceStep.Name"/>. A step added later is
/// triggerable with no new code; a name nothing registers refuses the request, by name.
/// </para>
/// <para>
/// "Now" means the next tick, without waiting for the interval. The idle gate still decides, as it does for the scheduled
/// pass, unless <see cref="SkipIdleGate"/> passes over it; a step with preconditions of its own (a heavy step's admission,
/// a gate step's own checks) keeps them either way.
/// </para>
/// <para>
/// A durable system command: dispatched in process it runs on this service; sent, it is broadcast, and each service
/// records its own request.
/// </para>
/// </remarks>
/// <param name="Tasks">The task and step names to run; null or empty runs every task and step.</param>
/// <docs>operations/infrastructure/run-on-demand#running-maintenance-now</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/MaintenanceRunRequestTests.cs</tests>
[PinnedId("2b7e0c94-61d3-4f8a-9c25-8a4e71d3b6f0")]
public sealed record RunMaintenanceNowCommand(string[]? Tasks = null) : IRunNowCommand {
  /// <summary>
  /// Pass over the idle gate: run the named tasks on the next tick even while the service is busy. Default false, because
  /// the gate exists for contention with live work.
  /// </summary>
  public bool SkipIdleGate { get; init; }

  /// <inheritdoc />
  public Guid? RequestId { get; init; }

  /// <inheritdoc />
  public bool ReportBack { get; init; }

  /// <inheritdoc />
  public string? Reason { get; init; }

  /// <inheritdoc />
  public string? RequestedBy { get; init; }

  /// <inheritdoc />
  public RunRequestSubmission ToSubmission(Guid requestId) => new() {
    RequestId = requestId,
    Kind = RunRequestKinds.MAINTENANCE,
    Targets = Tasks ?? [],
    SkipIdleGate = SkipIdleGate,
    ReportBack = ReportBack,
    Reason = Reason,
    RequestedBy = RequestedBy,
  };
}

/// <summary>
/// Runs one integrity check or integrity worker pass now (#3290), on the instance holding the maintainer duty.
/// </summary>
/// <remarks>
/// The checks (<see cref="RunIntegrityNowCommand.Checks"/>) are the registered integrity names: <c>checkpoint</c>,
/// <c>deep-audit</c>, <c>full-history-compare</c>, <c>seal-recheck</c>, <c>ledger-recheck</c>, <c>repair-drain</c>,
/// <c>integrity-delivery</c> and <c>origin-reattribution</c>. A run asked for now asks its origins now, rather than
/// skipping an origin whose window has not moved, so a fix can be confirmed at once. The deep audit and the full-history
/// compare can be limited to one origin service; another check refuses an origin.
/// </remarks>
/// <param name="Check">The check to run.</param>
/// <param name="OriginServiceId">The origin service to limit the check to, or null for every origin.</param>
/// <docs>operations/infrastructure/run-on-demand#running-integrity-checks-now</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
[PinnedId("6f1a9d37-0b4c-4e2e-8d71-c3b5a0e94f28")]
public sealed record RunIntegrityNowCommand(string Check, Guid? OriginServiceId = null) : IRunNowCommand {
  /// <summary>Every integrity check the framework registers, in the order the docs list them.</summary>
  public static IReadOnlyList<string> Checks { get; } = [
    RunNowActionNames.CHECKPOINT, RunNowActionNames.DEEP_AUDIT, RunNowActionNames.FULL_HISTORY_COMPARE,
    RunNowActionNames.SEAL_RECHECK, RunNowActionNames.LEDGER_RECHECK, RunNowActionNames.REPAIR_DRAIN,
    RunNowActionNames.INTEGRITY_DELIVERY, RunNowActionNames.ORIGIN_REATTRIBUTION,
  ];

  /// <inheritdoc />
  public Guid? RequestId { get; init; }

  /// <inheritdoc />
  public bool ReportBack { get; init; }

  /// <inheritdoc />
  public string? Reason { get; init; }

  /// <inheritdoc />
  public string? RequestedBy { get; init; }

  /// <inheritdoc />
  public RunRequestSubmission ToSubmission(Guid requestId) => new() {
    RequestId = requestId,
    Kind = RunRequestKinds.INTEGRITY,
    Targets = string.IsNullOrWhiteSpace(Check) ? [] : [Check],
    OriginServiceId = OriginServiceId,
    ReportBack = ReportBack,
    Reason = Reason,
    RequestedBy = RequestedBy,
  };
}

/// <summary>
/// Runs one pass of other timed workers now (#3290), on the instance holding the maintainer duty: dead-letter recovery,
/// the transport dead-letter drain, subscription backfill, subject retention, durable-signal retention, the orphan-inbox
/// janitor, the backlog-age and sequence-hold readings, and a recorded table rewrite (inside the maintenance window only).
/// </summary>
/// <remarks>
/// The message-processing workers (claim, the inbox and outbox drains, the perspective worker, lease renewal, the flush
/// workers) are not here: new work wakes them, so there is nothing scheduled to trigger.
/// </remarks>
/// <param name="Workers">The worker names to run (<see cref="RunNowActionNames"/>); at least one.</param>
/// <docs>operations/infrastructure/run-on-demand#running-other-workers-now</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
[PinnedId("d4e86b20-93a7-4c51-b0f6-17c2e9a58d3b")]
public sealed record RunWorkerNowCommand(string[] Workers) : IRunNowCommand {
  /// <inheritdoc />
  public Guid? RequestId { get; init; }

  /// <inheritdoc />
  public bool ReportBack { get; init; }

  /// <inheritdoc />
  public string? Reason { get; init; }

  /// <inheritdoc />
  public string? RequestedBy { get; init; }

  /// <inheritdoc />
  public RunRequestSubmission ToSubmission(Guid requestId) => new() {
    RequestId = requestId,
    Kind = RunRequestKinds.WORKER,
    Targets = Workers ?? [],
    ReportBack = ReportBack,
    Reason = Reason,
    RequestedBy = RequestedBy,
  };
}
