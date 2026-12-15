// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Rotates subject keys (#3089). A rotation is lazy: each key gets a new version that new writes seal under, and everything
/// sealed before keeps opening with the version its envelope pins. After a suspected compromise, a re-encryption is eager:
/// it finds every event, read model row and snapshot of this service that holds a value under an earlier version, seals
/// each again under the current one, and then retires the earlier versions, so the copies a compromise may have reached
/// (backups, replicas, broker copies) can no longer be opened.
/// </summary>
/// <remarks>
/// <para>
/// A re-encryption finds what it rewrites the way the erasure cascade finds what it clears: the streams whose events name
/// a key's subject, and each protected read model's own subject index. A dry run reports exactly the documents a run
/// re-encrypts. A run is resumable (what is done carries the current version and is not found again), and safe against a
/// concurrent write (a document changed since it was read is left and found again by the next pass) and against an erasure
/// (a destroyed key is never re-created, and its documents are left for the cascade).
/// </para>
/// <para>
/// Each service re-encrypts its own database. Earlier versions are retired only when asked, once a pass finds nothing left
/// under them and every process has had <see cref="SubjectKeyCacheOptions.MaxAge"/> since the rotation to stop sealing
/// under them; in a deployment where several services hold the keys' data, re-encrypt in each and retire in the last.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#key-rotation</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public interface ISubjectKeyRotator {
  /// <summary>
  /// Rotates every key <paramref name="selector"/> matches: each gets a new current version; the earlier ones stay. This
  /// instance seals under the new version at once, other processes within the key cache's maximum age.
  /// </summary>
  /// <param name="selector">The keys to rotate; at least one axis must be constrained.</param>
  /// <param name="dryRun">When <see langword="true"/>, returns the versions a rotation would make and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The new current version of each key rotated, or that would be.</returns>
  /// <exception cref="ArgumentException">The selector is fully open.</exception>
  ValueTask<SubjectKeyRotation> RotateAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default);

  /// <summary>
  /// Re-encrypts, under each key's current version, every value of this service's events, read model rows and snapshots
  /// that is sealed under an earlier version of a key <paramref name="selector"/> matches; then, when
  /// <see cref="SubjectKeyReencryptionOptions.Retire"/> asks and nothing is left, retires the earlier versions.
  /// </summary>
  /// <param name="selector">The keys whose earlier versions to re-encrypt from; at least one axis must be constrained.</param>
  /// <param name="options">What to do: a dry run, the retirement, the batch size; the defaults when <see langword="null"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was re-encrypted, or would be.</returns>
  /// <exception cref="ArgumentException">The selector is fully open.</exception>
  /// <exception cref="InvalidOperationException">No storage driver is registered, so there is nothing to find documents in.</exception>
  ValueTask<SubjectKeyReencryption> ReencryptAsync(
    SubjectKeySelector selector, SubjectKeyReencryptionOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>What a rotation made (#3089): each key's new current version.</summary>
/// <param name="Rotated">The new current version of each key, or that would be in a dry run.</param>
/// <param name="DryRun">Whether nothing was changed.</param>
/// <docs>fundamentals/security/subject-data-protection#key-rotation</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
public sealed record SubjectKeyRotation(IReadOnlyList<SubjectKeyVersion> Rotated, bool DryRun);

/// <summary>How a re-encryption runs (#3089).</summary>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
public sealed class SubjectKeyReencryptionOptions {
  /// <summary>Report what a run would re-encrypt, and change nothing.</summary>
  public bool DryRun { get; init; }

  /// <summary>
  /// Retire the earlier versions once a pass finds nothing left under them and the key cache's maximum age has passed since
  /// the rotation. Leave it off in each service but the last when several services hold the keys' data.
  /// </summary>
  public bool Retire { get; init; }

  /// <summary>How many documents are rewritten before the keys are read again, so an erasure meanwhile stops the run for its subject (default 100).</summary>
  public int BatchSize { get; init; } = 100;

  /// <summary>How many passes a run makes at most while concurrent writes leave documents to find again (default 5).</summary>
  public int MaxPasses { get; init; } = 5;
}

/// <summary>Where a sealed document is stored (#3089).</summary>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
public enum SealedDocumentKind {
  /// <summary>An event's payload.</summary>
  Event,

  /// <summary>A read model row's document.</summary>
  Row,

  /// <summary>A read model's snapshot.</summary>
  Snapshot,
}

/// <summary>One stored document that holds sealed values (#3089).</summary>
/// <param name="Kind">Where it is stored.</param>
/// <param name="Container">The event store for an event, the table for a row, the perspective for a snapshot.</param>
/// <param name="Id">The event id, the row id, or the stream a snapshot is of.</param>
/// <param name="SnapshotEventId">The event a snapshot was taken at; <see langword="null"/> for anything else.</param>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public readonly record struct SealedDocumentId(SealedDocumentKind Kind, string Container, Guid Id, Guid? SnapshotEventId = null);

/// <summary>A stored document and its JSON as it was read (#3089).</summary>
/// <param name="Id">Where it is stored.</param>
/// <param name="Json">The document, as read.</param>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public sealed record SealedDocument(SealedDocumentId Id, string Json);

/// <summary>What a re-encryption did, or would do (#3089).</summary>
/// <param name="Documents">The documents re-encrypted, or that would be.</param>
/// <param name="Unreadable">Values under an earlier version the key store no longer keeps: left as they are, already unreadable.</param>
/// <param name="ChangedConcurrently">Documents written by someone else between the read and the rewrite: left, and found again.</param>
/// <param name="Erased">Keys destroyed during the run: their documents are left for the erasure cascade.</param>
/// <param name="Retired">The earlier versions retired.</param>
/// <param name="RetireAfter">When retirement was asked but must wait for the key cache's maximum age: the time it may run again.</param>
/// <param name="Remaining">Documents still under an earlier version after the last pass (0 once done).</param>
/// <param name="DryRun">Whether nothing was changed.</param>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
public sealed record SubjectKeyReencryption(
  IReadOnlyList<SealedDocumentId> Documents, int Unreadable, int ChangedConcurrently, IReadOnlyList<SubjectKeyRef> Erased,
  IReadOnlyList<SubjectKeyVersion> Retired, DateTimeOffset? RetireAfter, int Remaining, bool DryRun);

/// <summary>
/// The audit record a re-encryption leaves in the service's database (#3089): no personal data, as an erasure tombstone.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="SubjectCount">How many subjects the selector named, or <see langword="null"/> for none (never which).</param>
/// <param name="Classes">The classes the selector named (labels).</param>
/// <param name="Purposes">The purposes the selector named (labels).</param>
/// <param name="Keys">How many keys it re-encrypted from.</param>
/// <param name="Events">Events re-encrypted.</param>
/// <param name="Rows">Read model rows re-encrypted.</param>
/// <param name="Snapshots">Snapshots re-encrypted.</param>
/// <param name="Unreadable">Values left under a version the store no longer keeps.</param>
/// <param name="Erased">Keys destroyed during the run.</param>
/// <param name="VersionsRetired">Earlier versions retired.</param>
/// <param name="StartedAt">When the run started.</param>
/// <param name="CompletedAt">When it completed.</param>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public sealed record SubjectKeyReencryptionRecord(
  Guid RunId, int? SubjectCount, IReadOnlyCollection<string>? Classes, IReadOnlyCollection<string?>? Purposes, int Keys, int Events, int Rows,
  int Snapshots, int Unreadable, int Erased, int VersionsRetired, DateTimeOffset StartedAt, DateTimeOffset CompletedAt);

/// <summary>
/// The document-level work of a re-encryption in a service's database (#3089): reading the documents that may hold sealed
/// values, and replacing one only if it is still as it was read. The storage driver registers it, beside the erasure
/// cascade's own (<see cref="ISubjectErasureRows"/>); it finds the streams that name a subject as the cascade's locator does.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public interface ISubjectKeyReencryptionStore : ISubjectStreamLocator {
  /// <summary>The payloads of the events that name any of <paramref name="subjects"/>.</summary>
  /// <param name="subjects">The subjects.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The events' payloads.</returns>
  ValueTask<IReadOnlyList<SealedDocument>> ReadEventsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default);

  /// <summary>
  /// The documents of <paramref name="table"/>'s rows keyed by one of <paramref name="streams"/> or whose model names one of
  /// <paramref name="subjects"/> (the row's subject index).
  /// </summary>
  /// <param name="table">The read model's table.</param>
  /// <param name="streams">The streams whose events name a subject.</param>
  /// <param name="subjects">The subjects.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows' documents.</returns>
  ValueTask<IReadOnlyList<SealedDocument>> ReadRowsAsync(
    string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default);

  /// <summary>The snapshots <paramref name="perspectiveName"/> took of <paramref name="streams"/>.</summary>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="streams">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The snapshots.</returns>
  ValueTask<IReadOnlyList<SealedDocument>> ReadSnapshotsAsync(
    string perspectiveName, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default);

  /// <summary>
  /// Replaces <paramref name="document"/> with <paramref name="json"/> if it is still exactly as it was read; nothing else
  /// about it changes (an event keeps its id, version, position and digest; a row its version).
  /// </summary>
  /// <param name="document">The document as it was read.</param>
  /// <param name="json">The re-encrypted document.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns><see langword="true"/> when it was replaced; <see langword="false"/> when it changed or is gone.</returns>
  ValueTask<bool> ReplaceAsync(SealedDocument document, string json, CancellationToken cancellationToken = default);

  /// <summary>Records a run in the service's audit (<c>wh_subject_key_reencryptions</c>).</summary>
  /// <param name="record">The run.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the record is written.</returns>
  ValueTask RecordAsync(SubjectKeyReencryptionRecord record, CancellationToken cancellationToken = default);
}
