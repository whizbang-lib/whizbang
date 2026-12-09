// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// A service's own durable record of the erasures it has cascaded (#2980): the cursor into the key store's erasure feed,
/// the claim that lets exactly one instance cascade each erasure, and the audit tombstone each cascade leaves. It lives in
/// the service's database, so a service that was down resumes from its cursor. The storage driver registers it.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public interface ISubjectErasureLedger {
  /// <summary>The last feed sequence this service has cascaded, or 0.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The cursor.</returns>
  ValueTask<long> GetCursorAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Claims the right to cascade the next erasure, or returns <see langword="null"/> at once when another instance holds
  /// it. The claim holds until it is completed or disposed, and ends with the instance's connection, so it never outlives
  /// a crashed instance.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The claim, or <see langword="null"/>.</returns>
  ValueTask<ISubjectErasureClaim?> TryClaimAsync(CancellationToken cancellationToken = default);
}

/// <summary>One instance's claim to cascade the next erasure. Disposing it without completing it changes nothing.</summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public interface ISubjectErasureClaim : IAsyncDisposable {
  /// <summary>The last feed sequence the service has cascaded, read under the claim.</summary>
  long Cursor { get; }

  /// <summary>
  /// Records <paramref name="erasure"/> as cascaded: writes its audit tombstone (no personal data: the selector's shape,
  /// the counts, the sequence and the times) and moves the cursor to its sequence, in one transaction.
  /// </summary>
  /// <param name="erasure">The erasure cascaded.</param>
  /// <param name="outcome">What the cascade did.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when both are committed.</returns>
  ValueTask CompleteAsync(SubjectErasure erasure, SubjectErasureOutcome outcome, CancellationToken cancellationToken = default);
}

/// <summary>Clears what one service holds for an erasure: the local half of erasing a subject (#2980).</summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
public interface ISubjectErasureCascade {
  /// <summary>
  /// Finds the streams that name the erased subjects and clears what the service holds for them. Throws when any part
  /// fails, leaving the cursor where it was, so the erasure is cascaded again; every step is idempotent.
  /// </summary>
  /// <param name="erasure">The erasure.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the cascade did.</returns>
  ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default);
}

/// <summary>
/// The row-level work of the erasure cascade in a service's database (#2980). The storage driver registers it; the
/// cascade decides which perspectives get which step.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public interface ISubjectErasureRows {
  /// <summary>The streams among <paramref name="streams"/> that have a row in <paramref name="table"/>.</summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams with a row.</returns>
  ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default);

  /// <summary>Deletes the rows of <paramref name="streams"/> in <paramref name="table"/>: an ephemeral projection's erasure.</summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows deleted.</returns>
  ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default);

  /// <summary>
  /// Removes the keyed hash from every sealed member of the rows of <paramref name="streams"/> in <paramref name="table"/>
  /// whose key is one of <paramref name="keys"/>. The sealed value stays: its key is gone, so it reads as erased.
  /// </summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="keys">The erased keys.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows changed.</returns>
  ValueTask<int> ClearIndexHashesAsync(
    string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default);

  /// <summary>
  /// Deletes every perspective snapshot of <paramref name="streams"/> taken so far: each was taken at or below the erasure,
  /// so it may hold what the erasure clears.
  /// </summary>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The snapshots deleted.</returns>
  ValueTask<int> InvalidateSnapshotsAsync(IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default);
}

/// <summary>What one service's cascade of one erasure did: the counts its audit tombstone records.</summary>
/// <param name="StreamsLocated">The service's streams that name an erased subject.</param>
/// <param name="StreamsRebuilt">Perspective streams rebuilt redacted (one per perspective and stream).</param>
/// <param name="RowsPurged">Ephemeral perspective rows deleted.</param>
/// <param name="HashesCleared">Perspective rows whose keyed hashes under an erased key were removed.</param>
/// <param name="SnapshotsInvalidated">Perspective snapshots deleted.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
public sealed record SubjectErasureOutcome(
  int StreamsLocated, int StreamsRebuilt, int RowsPurged, int HashesCleared, int SnapshotsInvalidated) {
  /// <summary>A cascade that found nothing to clear.</summary>
  public static SubjectErasureOutcome None { get; } = new(0, 0, 0, 0, 0);
}
