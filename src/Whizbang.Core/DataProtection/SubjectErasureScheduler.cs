// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Temporal;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The built-in <see cref="ISubjectErasureScheduler"/> (#3009): a thin layer over the temporal engine's
/// <see cref="IScheduleManager"/>. Nothing here is timing logic: the engine fires the occurrence, once, on the database's
/// clock, and the built-in receptor erases through <see cref="ISubjectEraser"/>.
/// </summary>
/// <param name="manager">The temporal engine's schedule manager, or <see langword="null"/> when no storage driver registers one.</param>
/// <param name="catalog">Reads pending erasures back from the engine's schedules, or <see langword="null"/>.</param>
/// <param name="timeProvider">The clock a requested time is checked against; the system clock when <see langword="null"/>.</param>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureSchedulerTests.cs</tests>
public sealed class SubjectErasureScheduler(IScheduleManager? manager, IPendingSubjectErasureCatalog? catalog, TimeProvider? timeProvider)
  : ISubjectErasureScheduler {
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  /// <inheritdoc />
  public ValueTask<PendingSubjectErasure> ScheduleSubjectAsync(
      Guid subject, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default) =>
    _scheduleAsync(new ScheduledSubjectErasure(subject, null, null), at, authorityPrincipalId, cancellationToken);

  /// <inheritdoc />
  public ValueTask<PendingSubjectErasure> ScheduleSubjectClassAsync(
      Guid subject, string dataClass, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    return _scheduleAsync(new ScheduledSubjectErasure(subject, dataClass, null), at, authorityPrincipalId, cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask<PendingSubjectErasure> ScheduleSubjectPurposeAsync(
      Guid subject, string dataClass, string purpose, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    ArgumentException.ThrowIfNullOrEmpty(purpose);
    return _scheduleAsync(new ScheduledSubjectErasure(subject, dataClass, purpose), at, authorityPrincipalId, cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<PendingSubjectErasure>> ListAsync(Guid? subject = null, CancellationToken cancellationToken = default) =>
    _catalog().ListAsync(subject, cancellationToken);

  /// <inheritdoc />
  public async ValueTask<PendingSubjectErasure?> RescheduleAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken = default) {
    _requireFuture(at);
    var engine = _manager();
    if (await _catalog().FindAsync(id, cancellationToken).ConfigureAwait(false) is not { } pending) {
      return null;
    }
    // The engine updates only a schedule that has not fired or been canceled, so one that fires meanwhile is not revived.
    // An update rewrites the occurrence's payload, so the target is sent again.
    var updated = await engine.UpdateAsync(id, new ScheduleUpdate {
      Kind = RecurrenceKind.OneShot,
      StartAt = at,
      EventDataJson = SubjectErasureSchedule.PayloadOf(new ScheduledSubjectErasure(pending.Subject, pending.DataClass, pending.Purpose)),
    }, expectedVersion: null, cancellationToken).ConfigureAwait(false);
    return updated is { } result ? pending with { DueAt = result.NextFireAt } : null;
  }

  /// <inheritdoc />
  public async ValueTask<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default) {
    var engine = _manager();
    // Only a scheduled erasure is canceled here: an id that names another schedule of the service is left alone.
    return await _catalog().FindAsync(id, cancellationToken).ConfigureAwait(false) is not null
      && await engine.CancelAsync(id, expectedVersion: null, cancellationToken).ConfigureAwait(false);
  }

  private async ValueTask<PendingSubjectErasure> _scheduleAsync(
      ScheduledSubjectErasure target, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken) {
    _requireFuture(at);
    if (authorityPrincipalId == Guid.Empty) {
      throw new ArgumentException(
        "A scheduled erasure fires with no interactive user, so the principal it runs as must be named.", nameof(authorityPrincipalId));
    }
    var handle = await _manager().CreateAsync(SubjectErasureSchedule.DefinitionOf(target, at, authorityPrincipalId), cancellationToken)
      .ConfigureAwait(false);
    return new PendingSubjectErasure(handle.ScheduleId, target.Subject, target.DataClass, target.Purpose, handle.NextFireAt);
  }

  private void _requireFuture(DateTimeOffset at) {
    if (at <= _time.GetUtcNow()) {
      throw new ArgumentOutOfRangeException(nameof(at), at,
        "A scheduled erasure's time must be in the future; to erase now, use ISubjectEraser.");
    }
  }

  private IScheduleManager _manager() => manager ?? throw _noEngine();

  private IPendingSubjectErasureCatalog _catalog() => catalog ?? throw _noEngine();

  private static InvalidOperationException _noEngine() => new(
    "Scheduling an erasure needs the temporal engine, which a storage driver registers (for example the PostgreSQL "
    + "drivers). This service has none, so nothing was scheduled.");
}
