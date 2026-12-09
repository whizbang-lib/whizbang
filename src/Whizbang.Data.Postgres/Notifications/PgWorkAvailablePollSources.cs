// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Pull source for <see cref="WorkOutboxAvailableSignal"/>, and the first of the three concrete
/// Postgres pull sources for the work-available signal types. Each asks the one question
/// <c>wh_claimable_work_exists</c> answers for its queue: is there work this pod's
/// <see cref="IServiceInstanceProvider.InstanceId"/> could take now (#2958). The shared plumbing (connection resolve,
/// parameter bind, error logging) lives on <see cref="PgWorkAvailablePollSourceBase{TSignal}"/>.
/// </summary>
/// <remarks>
/// Work the instance could take now is an unowned row that is due, in a partition it owns (ownership by map) or on a
/// stream no other instance holds, idle-band work only once the band is admitted by its time bound, or a lease of its
/// own that ran out. Work it holds under a live lease is not new: every claim re-offers it, so counting it made a
/// source true on every tick and woke the claim loop for nothing. A row not yet due, a withheld idle-band row and a row
/// in another instance's partition were the same.
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <docs>fundamentals/work-coordinator/claim-loop#pull-sources</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs</tests>
public sealed class PgOutboxWorkAvailablePollSource(
  TimeProvider clock,
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  ILogger<PgOutboxWorkAvailablePollSource> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  INotifySignalingGate? signalingGate = null,
  IProbeDataSource? notificationDataSource = null
) : PgWorkAvailablePollSourceBase<WorkOutboxAvailableSignal>(
  clock,
  TimeSpan.FromMilliseconds(WorkAvailablePollDefaults.INTERVAL_MILLISECONDS),
  options, configuration, instanceProvider, logger, connectionStringFallback, signalingGate, notificationDataSource) {
  /// <inheritdoc />
  protected override string DetectSql => "SELECT wh_claimable_work_exists(0::smallint, @instance_id, now())";
}

/// <summary>Pull source for <see cref="WorkInboxAvailableSignal"/>.</summary>
public sealed class PgInboxWorkAvailablePollSource(
  TimeProvider clock,
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  ILogger<PgInboxWorkAvailablePollSource> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  INotifySignalingGate? signalingGate = null,
  IProbeDataSource? notificationDataSource = null
) : PgWorkAvailablePollSourceBase<WorkInboxAvailableSignal>(
  clock,
  TimeSpan.FromMilliseconds(WorkAvailablePollDefaults.INTERVAL_MILLISECONDS),
  options, configuration, instanceProvider, logger, connectionStringFallback, signalingGate, notificationDataSource) {
  /// <inheritdoc />
  protected override string DetectSql => "SELECT wh_claimable_work_exists(1::smallint, @instance_id, now())";
}

/// <summary>Pull source for <see cref="WorkPerspectiveAvailableSignal"/>.</summary>
public sealed class PgPerspectiveWorkAvailablePollSource(
  TimeProvider clock,
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  ILogger<PgPerspectiveWorkAvailablePollSource> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  INotifySignalingGate? signalingGate = null,
  IProbeDataSource? notificationDataSource = null
) : PgWorkAvailablePollSourceBase<WorkPerspectiveAvailableSignal>(
  clock,
  TimeSpan.FromMilliseconds(WorkAvailablePollDefaults.INTERVAL_MILLISECONDS),
  options, configuration, instanceProvider, logger, connectionStringFallback, signalingGate, notificationDataSource) {
  /// <inheritdoc />
  protected override string DetectSql => "SELECT wh_claimable_work_exists(2::smallint, @instance_id, now())";
}

internal static class WorkAvailablePollDefaults {
#pragma warning disable CA1707 // project convention: public const values use UPPER_CASE_WITH_UNDERSCORES
  // Relaxed backstop cadence — NOTIFY carries latency, the poll only exists to plug missed
  // notifies + drive when NOTIFY is unavailable. Tightening happens with a follow-on adaptive
  // interval when we wire the health gate through the poll sources.
  public const int INTERVAL_MILLISECONDS = 5_000;
  // Idle backoff: after this many empty ticks at the base cadence the interval doubles per empty
  // tick up to the ceiling, and a hit or a gate flip restores the base. With every queue empty the
  // poll loops alone were committing over a hundred transactions a second per busy database.
  public const int IDLE_BACKOFF_AFTER_TICKS = 3;
  public const int IDLE_CEILING_MILLISECONDS = 60_000;
#pragma warning restore CA1707

  /// <summary>The backoff every store-backed pull source polls with.</summary>
  public static readonly PollIdleBackoff IdleBackoff =
    new(IDLE_BACKOFF_AFTER_TICKS, TimeSpan.FromMilliseconds(IDLE_CEILING_MILLISECONDS));
}
