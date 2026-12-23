// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// The management API for schedules (DB = source of truth). Create / pause / resume / cancel are
/// mutations that any instance may issue; a later increment also rings the arm-on-mutation doorbell so
/// the owning instance re-arms its in-memory timer. Backed by <c>wh_create_schedule</c> /
/// <c>wh_transition_schedule</c>. Pause/resume/cancel take an optional expected version for optimistic
/// concurrency and return <c>false</c> when the row was not in a transitionable state or the version
/// did not match.
/// </summary>
/// <docs>fundamentals/dispatcher/dispatch-patterns</docs>
public interface IScheduleManager {
  /// <summary>
  /// Create a schedule, or register it again when its <see cref="ScheduleDefinition.Key"/> exists, which an application
  /// does at every start. A recurring schedule whose definition is unchanged is left as it is, its next fire included; a
  /// changed definition takes effect, and the next fire moves only when the cadence (kind, interval, cron, time zone or
  /// start) changed. A paused schedule stays paused either way: only <see cref="ResumeAsync"/> ends a pause. A canceled
  /// schedule, and a one-shot, is armed again at the time the definition gives.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#registering-a-schedule-again</docs>
  Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default);

  /// <summary>Pause an Active schedule. Returns whether the transition applied.</summary>
  Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default);

  /// <summary>Resume a Paused schedule. Returns whether the transition applied.</summary>
  Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default);

  /// <summary>Cancel a schedule (no future fires). Returns whether the transition applied.</summary>
  Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Cancel the schedule created under <paramref name="key"/> (<see cref="ScheduleDefinition.Key"/>), so it fires no
  /// more (#2586). Returns whether a schedule was canceled: <c>false</c> when no schedule has the key or it is already
  /// terminal, which is not an error, so a caller that only wants the key to end up inactive can call it on every start.
  /// </summary>
  /// <param name="key">The schedule's idempotent create-or-update key.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether an Active or Paused schedule was canceled.</returns>
  Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default);

  /// <summary>
  /// The schedules of the event type whose <c>[PinnedId]</c> is <paramref name="pinnedId"/>, in every status, ordered by
  /// key. A pinned id outlives a rename of the type, where the stored name does not. A schedule whose type has no pinned
  /// id, or that a release before the id was recorded stored and nothing has registered since, is not found.
  /// </summary>
  /// <param name="pinnedId">The event type's pinned id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The schedules; empty when the type has none.</returns>
  /// <docs>fundamentals/temporal/temporal-engine#finding-schedules-by-event-type</docs>
  Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Fire an <b>extra</b> occurrence for a non-terminal schedule right now, <b>without disturbing its
  /// cadence</b> — <c>next_fire_at</c> / <c>last_fire_at</c> / <c>occurrence_count</c> are untouched, so
  /// the regular schedule continues exactly as it would have and the manual fire does not consume a
  /// <see cref="ScheduleDefinition.MaxOccurrences"/> slot. Logged as a <c>TriggeredEarly</c> run.
  /// Returns the spawned occurrence id, or <c>null</c> when the schedule is missing or terminal.
  /// </summary>
  Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Reconfigure a non-terminal schedule and recompute its next fire. Returns the recomputed next fire +
  /// new version, or <c>null</c> when the schedule is missing, terminal, or the expected version did not
  /// match. Identity / stream / event-type are immutable here — see <see cref="ScheduleUpdate"/>.
  /// </summary>
  Task<ScheduleUpdateResult?> UpdateAsync(
    Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default);
}
