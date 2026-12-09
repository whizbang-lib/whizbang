// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Erases data subjects (#2980): destroys the keys their protected data is sealed under, in the shared key store, so the
/// data is unreadable in every service, every transport copy, replica and backup at once. Every service then follows the
/// key store's erasure feed and clears what it holds itself: cached keys, projections that hold the data in plaintext,
/// hashed lookups and snapshots (see <see cref="SubjectErasureFollower"/>).
/// </summary>
/// <remarks>
/// <para>
/// Every operation takes <c>dryRun</c>: with it the call changes nothing and returns exactly what the same call without it
/// then erases, the keys and this service's streams, so an operator or an approval step always looks first. A real
/// erasure returns the same set as its record. Erasing is idempotent: keys already gone are absent from the result.
/// </para>
/// <para>A selector that constrains no axis is refused, dry run or not, so erasing everyone is never an accident.</para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#erasing-a-subject</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
public interface ISubjectEraser {
  /// <summary>Erases every key of <paramref name="subject"/>: full erasure.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys erased (or that would be) and this service's streams that hold them.</returns>
  ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default);

  /// <summary>Erases every key of one class of <paramref name="subject"/>, every purpose included.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class, for example <see cref="Attributes.DataClass.PersonalData"/>.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys erased (or that would be) and this service's streams that hold them.</returns>
  ValueTask<SubjectErasureResult> EraseSubjectClassAsync(
    Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default);

  /// <summary>Erases one purpose key of one class of <paramref name="subject"/>: a withdrawn consent, for example.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="purpose">The purpose.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys erased (or that would be) and this service's streams that hold them.</returns>
  ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
    Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default);

  /// <summary>
  /// Erases every key <paramref name="selector"/> matches: a batch of subjects, or a class or purpose across every subject.
  /// </summary>
  /// <param name="selector">The keys to erase; at least one axis must be constrained.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys erased (or that would be) and this service's streams that hold them.</returns>
  /// <exception cref="ArgumentException">The selector is fully open.</exception>
  ValueTask<SubjectErasureResult> EraseManyAsync(
    SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default);
}

/// <summary>What an erasure removed, or would remove: the keys, and the streams of this service that hold their data.</summary>
/// <param name="DryRun">Whether this was a preview that changed nothing.</param>
/// <param name="Keys">The keys erased, or that would be.</param>
/// <param name="Streams">
/// This service's streams whose events name an erased subject: the streams its erasure cascade clears. Empty when the
/// service has no stream locator (no storage driver registered).
/// </param>
/// <docs>fundamentals/security/subject-data-protection#erasing-a-subject</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
public sealed record SubjectErasureResult(bool DryRun, IReadOnlyList<SubjectKeyRef> Keys, IReadOnlyList<Guid> Streams);

/// <summary>
/// Finds the streams of this service whose events name any of a set of subjects: the erasure locator, served by the event
/// store's subject index (<c>wh_event_store.subject_ids</c>). The storage driver registers it.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public interface ISubjectStreamLocator {
  /// <summary>The distinct streams whose events name any of <paramref name="subjects"/>.</summary>
  /// <param name="subjects">The subjects.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams, in ascending order.</returns>
  ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default);
}
