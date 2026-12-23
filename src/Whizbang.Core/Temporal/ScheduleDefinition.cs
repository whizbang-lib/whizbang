// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// The configuration for creating (or idempotently updating) a schedule via <see cref="IScheduleManager"/>.
/// Maps to <c>wh_create_schedule</c>; the initial <c>next_fire_at</c> is computed DB-side from the
/// recurrence config (one-shot at <see cref="StartAt"/>, interval one <see cref="Interval"/> out or at
/// <see cref="StartAt"/>, cron via the next match after <see cref="StartAt"/>/now).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine</docs>
public sealed record ScheduleDefinition {
  /// <summary>The occurrence event type to spawn each fire. Required.</summary>
  public required string EventType { get; init; }

  /// <summary>
  /// <b>Required.</b> The principal each occurrence <em>runs as</em>. An async fire has no interactive
  /// user, so the security context must be stated explicitly — there is deliberately no implicit
  /// "creator becomes the authority" fallback, because that decision has real consequences (see
  /// <see cref="IScheduleFireHook"/> for what happens when that principal later becomes invalid).
  /// </summary>
  public required Guid AuthorityPrincipalId { get; init; }

  /// <summary>
  /// A <b>snapshot</b> of the authority principal's claims/roles at create time (JSON), carried on every
  /// occurrence. It can go stale — the pre-fire hook is the seam for re-resolving it per fire, since the
  /// framework can't know how to re-resolve an arbitrary principal.
  /// </summary>
  public string? AuthorityClaimsJson { get; init; }

  /// <summary>Explicit id; when null a time-ordered id is generated.</summary>
  public Guid? ScheduleId { get; init; }

  /// <summary>Optional developer key — creating again with the same key updates in place (idempotent).</summary>
  public string? Key { get; init; }

  /// <summary>The stream that owns the schedule (partition routing + arm-on-mutation NOTIFY target).</summary>
  public Guid StreamId { get; init; }

  /// <summary>
  /// The partition whose owner fires the schedule. <c>null</c>, the default, derives it from <see cref="StreamId"/>, the
  /// number the stream's own work has, so schedules spread over the instances as streams do and a schedule fires on the
  /// instance that handles its occurrences. Set it only to pin schedules together; a value set here is used as it is.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#a-schedules-partition</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchedulePartitionTests.cs</tests>
  public int? PartitionNumber { get; init; }

  /// <summary>How the schedule recurs.</summary>
  public RecurrenceKind Kind { get; init; }

  /// <summary>Spacing for <see cref="RecurrenceKind.Interval"/>. Required for that kind.</summary>
  public TimeSpan? Interval { get; init; }

  /// <summary>Cron expression for <see cref="RecurrenceKind.Cron"/>. Required for that kind.</summary>
  public string? Cron { get; init; }

  /// <summary>Timezone for cron evaluation (defaults to UTC).</summary>
  public string? TimeZone { get; init; }

  /// <summary>Anchor / one-shot fire time; defaults to now for interval/cron.</summary>
  public DateTimeOffset? StartAt { get; init; }

  /// <summary>Optional upper bound — the schedule completes once the next fire would exceed this.</summary>
  public DateTimeOffset? UntilAt { get; init; }

  /// <summary>Optional cap on total occurrences.</summary>
  public long? MaxOccurrences { get; init; }

  /// <summary>Missed-fire handling (default coalesce).</summary>
  public MisfirePolicy MisfirePolicy { get; init; } = MisfirePolicy.Coalesce;

  /// <summary>
  /// Burst bound for <see cref="Temporal.MisfirePolicy.CatchUp"/>: never replay occurrences older than
  /// this. A long outage therefore replays only the recent window instead of an unbounded storm.
  /// <c>null</c> = unbounded. Ignored by the other misfire policies (they fast-forward anyway).
  /// </summary>
  public TimeSpan? CatchUpLookback { get; init; }

  /// <summary>Per-schedule delivery guarantee (default at-least-once).</summary>
  public ScheduleDeliveryGuarantee DeliveryGuarantee { get; init; } = ScheduleDeliveryGuarantee.AtLeastOnce;

  /// <summary>
  /// Whether a recurring schedule skips a fire that comes due while its previous occurrence is still pending, so a slow
  /// receptor does not leave a queue of ticks (default <c>false</c>: every due fire is stored). Pending means the
  /// occurrence is neither completed nor dead-lettered. A skipped fire is recorded in the run history, does not count
  /// toward <see cref="MaxOccurrences"/>, and is not made up for: the next one is the first still to come. An occurrence
  /// fired by <see cref="IScheduleManager.TriggerNowAsync"/> is extra and is not waited for. A one-shot has no previous
  /// occurrence, so it ignores this.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleSkipWhilePendingTests.cs</tests>
  public bool SkipWhilePending { get; init; }

  /// <summary>
  /// How long the schedule's runs are kept in the run history (<c>wh_schedule_runs</c>). <c>null</c>, the default, keeps
  /// them as long as the service does (<c>Whizbang:Workers:Maintenance:Retention:ScheduleRunDays</c>, 30 days). The newest run is
  /// kept whatever its age. Must be positive.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#how-long-runs-are-kept</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunRetentionTests.cs</tests>
  public TimeSpan? RunRetention { get; init; }

  /// <summary>
  /// Stores the schedule's occurrences as ephemeral events, removed once handled, although their type does not say so
  /// (default <c>false</c>). It is for an occurrence type that is a command, which has no ephemeral mode of its own. An
  /// event type declares <c>[Ephemeral]</c> instead, which a schedule honors with nothing set here, its time to live
  /// included. An ephemeral occurrence is refused on a stream that holds permanent events (WHIZ133), so give the schedule
  /// a stream of its own; on one that already holds them the occurrences stay permanent and a warning says so.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralScheduleTests.cs</tests>
  public bool Ephemeral { get; init; }

  /// <summary>JSON payload carried by each occurrence (null =&gt; none).</summary>
  public string? EventDataJson { get; init; }

  /// <summary>JSON scope (tenant/user) carried by each occurrence (null =&gt; none).</summary>
  public string? ScopeJson { get; init; }
}
