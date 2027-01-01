// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Signals;

namespace Whizbang.Core.RunRequests;

/// <summary>
/// On-demand runs (<c>Whizbang:RunRequests</c>, #3290). Every setting has a working default; a host that configures
/// nothing can run the framework's scheduled work on demand, behind the idle gate.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
public sealed class RunRequestOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:RunRequests";

  /// <summary>
  /// Whether this service takes run requests. Default true. While false, every request is recorded refused, so the
  /// caller learns why nothing ran.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// How long a duty holder's claim on a request holds before another instance may reclaim it (its holder died while
  /// running it). Renewed after each task, so it bounds one task, not the request. Default 15 minutes.
  /// </summary>
  public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(15);

  /// <summary>The most requests one tick claims. Default 10; the rest wait for the next tick.</summary>
  public int MaxRequestsPerTick { get; set; } = 10;

  /// <summary>The most names one request may name. Default 64; a request naming more is refused.</summary>
  public int MaxTargets { get; set; } = 64;

  /// <summary>
  /// The start of the daily maintenance window, as a time of day in UTC (for example <c>02:00:00</c>). The only work
  /// that waits for the window is a recorded table rewrite performed now (<c>table-rewrite</c>), which takes locks a
  /// live service should not meet unannounced. Null (the default) means no window: that request is refused.
  /// </summary>
  public TimeSpan? MaintenanceWindowStart { get; set; }

  /// <summary>How long the daily maintenance window lasts. Default 2 hours; ignored without a start.</summary>
  public TimeSpan MaintenanceWindowDuration { get; set; } = TimeSpan.FromHours(2);

  /// <summary>
  /// Whether <paramref name="now"/> falls inside the daily maintenance window. A window that crosses midnight (a start
  /// of 23:00 and a duration of 2 hours) holds until 01:00.
  /// </summary>
  /// <param name="now">The time to judge.</param>
  /// <returns>Whether it is inside the window; false when no window is configured.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
  public bool IsInsideMaintenanceWindow(DateTimeOffset now) {
    if (MaintenanceWindowStart is not { } start || MaintenanceWindowDuration <= TimeSpan.Zero) {
      return false;
    }
    var sinceStart = now.UtcDateTime.TimeOfDay - start;
    if (sinceStart < TimeSpan.Zero) {
      sinceStart += TimeSpan.FromDays(1);
    }
    return sinceStart < MaintenanceWindowDuration;
  }
}

/// <summary>
/// The end of an on-demand run (#3290), published only when the request asked for it (<c>ReportBack</c>). Carries each
/// task's outcome and duration, so the caller can wait on its request id and a consumer can monitor runs.
/// </summary>
/// <param name="RequestId">The request; also the event's stream.</param>
/// <param name="Kind">The request's kind.</param>
/// <param name="Status">Done, Failed or Refused.</param>
/// <param name="Results">Each task's outcome, in the order it ran.</param>
/// <param name="Error">Why the request was refused or failed as a whole, or null.</param>
/// <param name="ServiceName">The service that ran it.</param>
/// <param name="CompletedAt">When it ended.</param>
/// <docs>operations/infrastructure/run-on-demand#reporting-back</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestExecutorTests.cs:ARequestThatAsksForIt_PublishesItsCompletion_WithEveryTasksOutcomeAsync</tests>
[PinnedId("8c3d2a61-4f7e-4b9a-a1d5-2e60b9c4f713")]
public sealed record RunRequestCompleted(
    [property: StreamId] Guid RequestId,
    string Kind,
    RunRequestStatus Status,
    IReadOnlyList<RunTaskResult> Results,
    string? Error,
    string? ServiceName,
    DateTimeOffset CompletedAt) : Events.System.IEphemeralSystemEvent;

/// <summary>
/// Doorbell that a run request was recorded (#3290). Wire-name <c>"run-request"</c>; the request table's submit function
/// rings it at commit, and the maintenance worker on every instance wakes for a tick at once. Only the duty holder claims.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
[WireName("run-request")]
public readonly record struct RunRequestSubmittedSignal : ISignal {
  /// <inheritdoc />
  public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
  /// <inheritdoc />
  public static SignalTargeting Targeting => SignalTargeting.Broadcast;
}
