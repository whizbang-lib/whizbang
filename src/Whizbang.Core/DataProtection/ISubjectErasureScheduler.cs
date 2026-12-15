// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Schedules erasures for a future time (#3009): of a subject, of one of its data classes, or of one purpose of a class.
/// A scheduled erasure is a one-shot schedule on the temporal engine, so it fires once, survives a restart, and can be
/// listed, rescheduled and canceled until it fires. When it fires it erases through <see cref="ISubjectEraser"/>, the
/// on-demand path, so its feed entry, cascade and tombstone are the same, recorded with origin
/// <see cref="SubjectErasureOrigin.Scheduled"/>.
/// </summary>
/// <remarks>
/// There is one pending erasure per target (subject, class, purpose): scheduling the same target again moves it. Every
/// operation needs the temporal engine, which a storage driver registers, and refuses with
/// <see cref="InvalidOperationException"/> without it.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureSchedulerTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ScheduledErasureTests.cs</tests>
public interface ISubjectErasureScheduler {
  /// <summary>Schedules the erasure of every key of <paramref name="subject"/>.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="at">When to erase; in the future.</param>
  /// <param name="authorityPrincipalId">The principal the erasure runs as when it fires; never empty.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasure.</returns>
  ValueTask<PendingSubjectErasure> ScheduleSubjectAsync(
    Guid subject, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default);

  /// <summary>Schedules the erasure of every key of one class of <paramref name="subject"/>.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="at">When to erase; in the future.</param>
  /// <param name="authorityPrincipalId">The principal the erasure runs as when it fires; never empty.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasure.</returns>
  ValueTask<PendingSubjectErasure> ScheduleSubjectClassAsync(
    Guid subject, string dataClass, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default);

  /// <summary>Schedules the erasure of one purpose key of one class of <paramref name="subject"/>.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="purpose">The purpose.</param>
  /// <param name="at">When to erase; in the future.</param>
  /// <param name="authorityPrincipalId">The principal the erasure runs as when it fires; never empty.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasure.</returns>
  ValueTask<PendingSubjectErasure> ScheduleSubjectPurposeAsync(
    Guid subject, string dataClass, string purpose, DateTimeOffset at, Guid authorityPrincipalId, CancellationToken cancellationToken = default);

  /// <summary>The scheduled erasures that have not fired, soonest first: of <paramref name="subject"/>, or all of them.</summary>
  /// <param name="subject">The subject, or <see langword="null"/> for every subject.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasures.</returns>
  ValueTask<IReadOnlyList<PendingSubjectErasure>> ListAsync(Guid? subject = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Moves a pending erasure to <paramref name="at"/>: it fires then and not at its earlier time. Answers
  /// <see langword="null"/> when <paramref name="id"/> names no pending erasure (never scheduled, canceled, or already
  /// fired).
  /// </summary>
  /// <param name="id">The pending erasure's id.</param>
  /// <param name="at">The new time; in the future.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasure at its new time, or <see langword="null"/>.</returns>
  ValueTask<PendingSubjectErasure?> RescheduleAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken = default);

  /// <summary>Cancels a pending erasure, so it never fires. Answers whether one was canceled.</summary>
  /// <param name="id">The pending erasure's id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether a pending erasure was canceled.</returns>
  ValueTask<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads the scheduled erasures that have not fired from the temporal engine's schedules (#3009). The storage driver
/// registers it; the schedules stay the one record, so nothing is kept beside them.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ScheduledErasureTests.cs</tests>
public interface IPendingSubjectErasureCatalog {
  /// <summary>The active scheduled erasures of <paramref name="subject"/>, or of every subject, soonest first.</summary>
  /// <param name="subject">The subject, or <see langword="null"/> for all.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasures.</returns>
  ValueTask<IReadOnlyList<PendingSubjectErasure>> ListAsync(Guid? subject, CancellationToken cancellationToken = default);

  /// <summary>The active scheduled erasure with <paramref name="id"/>, or <see langword="null"/>.</summary>
  /// <param name="id">The schedule's id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pending erasure, or <see langword="null"/>.</returns>
  ValueTask<PendingSubjectErasure?> FindAsync(Guid id, CancellationToken cancellationToken = default);
}
