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
  /// <summary>
  /// The rows of <paramref name="table"/> to clear: those keyed by one of <paramref name="streams"/>, and, when
  /// <paramref name="subjects"/> is given, those whose model names one of them as a data subject (the row's
  /// <c>subject_ids</c>, the read model's own erasure locator), whatever stream they are keyed by.
  /// </summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="streams">The streams whose events name an erased subject.</param>
  /// <param name="subjects">The erased subjects, for a table whose rows record their model's subjects; otherwise
  /// <see langword="null"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows' ids, in ascending order.</returns>
  ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(
    string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid>? subjects, CancellationToken cancellationToken = default);

  /// <summary>Deletes the rows <paramref name="rows"/> of <paramref name="table"/>: an ephemeral projection's erasure.</summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="rows">The rows.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows deleted.</returns>
  ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default);

  /// <summary>
  /// Removes the keyed hash from every sealed member of the rows <paramref name="rows"/> of <paramref name="table"/> whose
  /// key is one of <paramref name="keys"/>. The sealed value stays: its key is gone, so it reads as erased.
  /// </summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="keys">The erased keys.</param>
  /// <param name="rows">The rows.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows changed.</returns>
  ValueTask<int> ClearIndexHashesAsync(
    string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default);

  /// <summary>
  /// Removes each of <paramref name="redactions"/>'s members from the documents of the rows <paramref name="rows"/> of
  /// <paramref name="table"/> where it belongs to an erased subject, so it reads back as its type's default: how a row that
  /// no rebuild reaches is erased in place. The row's version moves, so a write prepared from the row before is refused.
  /// </summary>
  /// <param name="table">The perspective's table.</param>
  /// <param name="rows">The rows.</param>
  /// <param name="redactions">The members to remove, each with the subjects it is removed for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows changed.</returns>
  ValueTask<int> RedactRowsAsync(
    string table, IReadOnlyCollection<Guid> rows, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default);

  /// <summary>
  /// Removes each of <paramref name="redactions"/>'s members from <paramref name="perspectiveName"/>'s snapshots of
  /// <paramref name="streams"/> where it belongs to an erased subject. A snapshot is redacted, never deleted: it may be the
  /// only copy of a truncated stream's early history, whose state that is not the subject's stays.
  /// </summary>
  /// <param name="perspectiveName">The perspective the snapshots are of.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="redactions">The members to remove, each with the subjects it is removed for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The snapshots changed.</returns>
  ValueTask<int> RedactSnapshotsAsync(
    string perspectiveName, IReadOnlyCollection<Guid> streams, IReadOnlyList<ProtectedMemberRedaction> redactions,
    CancellationToken cancellationToken = default);
}

/// <summary>
/// One protected member of a stored perspective document to remove where it belongs to an erased subject (#2980): a sealed
/// value naming the subject and a key of the member's class and purpose, or a plaintext value whose model names the
/// subject in the member's subject id member.
/// </summary>
/// <param name="JsonName">The member's name in the stored document.</param>
/// <param name="SubjectJsonName">The name of the subject id member a plaintext value belongs to, or <see langword="null"/>
/// when the model names none.</param>
/// <param name="DataClass">The member's data class.</param>
/// <param name="Purpose">The member's purpose, or <see langword="null"/>.</param>
/// <param name="Subjects">The subjects whose key of this class and purpose was erased.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
public sealed record ProtectedMemberRedaction(
  string JsonName, string? SubjectJsonName, string DataClass, string? Purpose, IReadOnlyCollection<Guid> Subjects) {
  /// <summary>
  /// The column the subject id is stored in when it is a physical field kept out of the document; a row's plaintext value
  /// is then matched by the column, a snapshot's still by <see cref="SubjectJsonName"/>.
  /// </summary>
  public string? SubjectColumn { get; init; }
}

/// <summary>What one service's cascade of one erasure did: the counts its audit tombstone records.</summary>
/// <param name="StreamsLocated">The service's streams whose events name an erased subject.</param>
/// <param name="StreamsRebuilt">Perspective streams rebuilt redacted (one per perspective and stream).</param>
/// <param name="RowsPurged">Ephemeral perspective rows deleted.</param>
/// <param name="RowsRedacted">Perspective rows no rebuild reaches (keyed by another stream) whose erased members were
/// removed in place.</param>
/// <param name="HashesCleared">Perspective rows whose keyed hashes under an erased key were removed.</param>
/// <param name="SnapshotsRedacted">Perspective snapshots whose erased members were removed.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
public sealed record SubjectErasureOutcome(
  int StreamsLocated, int StreamsRebuilt, int RowsPurged, int RowsRedacted, int HashesCleared, int SnapshotsRedacted) {
  /// <summary>A cascade that found nothing to clear.</summary>
  public static SubjectErasureOutcome None { get; } = new(0, 0, 0, 0, 0, 0);
}
