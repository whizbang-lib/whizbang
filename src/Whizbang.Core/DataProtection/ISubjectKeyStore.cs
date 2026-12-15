// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Holds the data-encryption keys of every (subject, class, purpose), outside the database that holds the data they
/// protect, so destroying a key erases what it protected everywhere: the event store, every transport copy, replicas and
/// backups. One store is shared by every service that reads the data.
/// </summary>
/// <remarks>
/// <para>
/// A provider implements the five bulk operations; the single-key operations are defined over them. Every destroy takes
/// <c>dryRun</c>: with it the call returns exactly the keys a real destroy would remove and changes nothing, and a real
/// destroy returns the same set as its record of what it removed. Destroying is idempotent: a key already gone is simply
/// absent from the result. A destroy refuses a fully open <see cref="SubjectKeySelector"/>.
/// </para>
/// <para>
/// Applications reach keys through the pipeline (<see cref="ISubjectKeyCache"/>), never directly: the dispatcher and every
/// event-store read resolve the keys a message needs before it is serialized or read.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-key-store</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreDefaultsTests.cs</tests>
public interface ISubjectKeyStore {
  /// <summary>The keys of <paramref name="refs"/>, creating and keeping a new independent key for each one that has none.</summary>
  /// <param name="refs">The keys a write needs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Every requested key.</returns>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(
    IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default);

  /// <summary>The keys of <paramref name="refs"/> that exist; a destroyed or never-created key is absent.</summary>
  /// <param name="refs">The keys a read needs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys found.</returns>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
    IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default);

  /// <summary>Every key the selector matches.</summary>
  /// <param name="selector">The keys to warm.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys found.</returns>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
    SubjectKeySelector selector, CancellationToken cancellationToken = default);

  /// <summary>The references of every key the selector matches, without key material: what is held about a subject.</summary>
  /// <param name="selector">The keys to list.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The references found.</returns>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default);

  /// <summary>Destroys every key the selector matches, physically, and returns the keys removed.</summary>
  /// <param name="selector">The keys to destroy; at least one axis must be constrained.</param>
  /// <param name="dryRun">When <see langword="true"/>, returns what would be removed and removes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys removed, or that would be.</returns>
  /// <exception cref="ArgumentException">The selector is fully open.</exception>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
    SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default);

  /// <summary>
  /// The sequence of the newest entry in the store's erasure feed (#2980), or 0 when nothing has been erased. A service
  /// compares it with its own cursor to learn that it has erasures to apply.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The feed's head.</returns>
  /// <docs>fundamentals/security/subject-data-protection#the-erasure-feed</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs</tests>
  ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// The erasure feed's entries after <paramref name="afterSequence"/>, oldest first, at most <paramref name="max"/>
  /// (#2980). A destroy appends its entry in the same transaction that removes the keys; a dry run appends nothing.
  /// </summary>
  /// <param name="afterSequence">The last sequence the caller has applied; 0 reads from the start.</param>
  /// <param name="max">The most entries to return.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The entries, in sequence order.</returns>
  /// <docs>fundamentals/security/subject-data-protection#the-erasure-feed</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs</tests>
  ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(
    long afterSequence, int max, CancellationToken cancellationToken = default);

  /// <summary>
  /// The index keys of <paramref name="slices"/>, creating and keeping a new key for each one that has none (#2918). An index
  /// key belongs to a (class, purpose), not a subject: it keys the hash a hashed lookup on a protected perspective model
  /// member compares, so one key serves every subject, and no subject's erasure destroys it. A provider that holds no index
  /// keys refuses, so a service whose models declare hashed lookups fails to start rather than store them unhashed.
  /// </summary>
  /// <param name="slices">The (class, purpose) pairs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Every requested key.</returns>
  /// <exception cref="NotSupportedException">The provider holds no index keys.</exception>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreDefaultsTests.cs</tests>
  ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException(
      $"{TypeNameFormatter.DisplayName(GetType())} holds no index keys, which hashed lookups on protected perspective model "
      + "members ([Protected(..., Indexed = true)]) need: use a key store that holds them, such as the key database.");

  /// <summary>The key for one (subject, class, purpose), creating it on first use.</summary>
  /// <param name="key">The key reference.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The key.</returns>
  async ValueTask<SubjectKey> GetOrCreateAsync(SubjectKeyRef key, CancellationToken cancellationToken = default) =>
    (await GetOrCreateManyAsync([key], cancellationToken).ConfigureAwait(false))[key];

  /// <summary>The key for one (subject, class, purpose), or <see langword="null"/> once it is destroyed.</summary>
  /// <param name="key">The key reference.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The key, or <see langword="null"/>.</returns>
  async ValueTask<SubjectKey?> TryGetAsync(SubjectKeyRef key, CancellationToken cancellationToken = default) =>
    (await GetManyAsync([key], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(key);

  /// <summary>Destroys one purpose key of a subject's class: a withdrawn consent, for example.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="purpose">The purpose.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys removed, or that would be.</returns>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyPurposeAsync(
    Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrEmpty(purpose);
    return DestroyManyAsync(SubjectKeySelector.ForPurpose(subject, dataClass, purpose), dryRun, cancellationToken);
  }

  /// <summary>Destroys every key of a subject's class, every purpose included: all personal data, keeping financial data.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys removed, or that would be.</returns>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(
    Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
    DestroyManyAsync(SubjectKeySelector.ForClass(subject, dataClass), dryRun, cancellationToken);

  /// <summary>Destroys every key of a subject: full erasure.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dryRun">When <see langword="true"/>, previews and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The keys removed, or that would be.</returns>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAllAsync(
    Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
    DestroyManyAsync(SubjectKeySelector.ForSubject(subject), dryRun, cancellationToken);

  /// <summary>
  /// Whether this provider applies <see cref="SubjectKeySelector.CreatedBefore"/> in every selector operation
  /// (<see cref="GetManyAsync(SubjectKeySelector, CancellationToken)"/>, <see cref="DescribeAsync"/> and
  /// <see cref="DestroyManyAsync"/>, dry run included) (#3009). <see langword="false"/> unless the provider says
  /// otherwise, so a provider written before the bound existed, or one that forgets it, is never handed an age-bound
  /// selector: the store a service resolves refuses it with <see cref="NotSupportedException"/> and a retention sweep
  /// does not run, rather than the bound being dropped and every key of the class and purpose erased. A provider that
  /// returns <see langword="true"/> runs <c>SubjectKeyStoreContractTests</c> to prove it.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#an-age-bound-is-honored-or-refused</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreAgeBoundTests.cs</tests>
  bool SupportsCreatedBefore => false;

  /// <summary>
  /// Every version of each key in <paramref name="refs"/> that exists, oldest first, the current one last (#3089): what a
  /// read needs, since a sealed value pins the version it was sealed under and a rotated key keeps its earlier versions
  /// until they are retired. A destroyed or never-created key is absent. The default answers the current version alone,
  /// which is every version a provider that never rotates holds.
  /// </summary>
  /// <param name="refs">The keys a read needs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each key's versions.</returns>
  /// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreDefaultsTests.cs</tests>
  async ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    (await GetManyAsync(refs, cancellationToken).ConfigureAwait(false))
      .ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<SubjectKey>)[pair.Value]);

  /// <summary>
  /// Rotates each key in <paramref name="refs"/> that exists (#3089): a new version, with new key material under the same
  /// key id, becomes current, and the earlier versions are kept so every value sealed under them still opens. A key that
  /// does not exist is not created. The key's age, which retention measures, is unchanged. A provider that keeps no
  /// versions refuses.
  /// </summary>
  /// <param name="refs">The keys to rotate.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each rotated key's new current version.</returns>
  /// <exception cref="NotSupportedException">The provider keeps no key versions.</exception>
  /// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreDefaultsTests.cs</tests>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException(SubjectKeyStoreVersions.Refusal(this, "rotates no keys"));

  /// <summary>
  /// Destroys the earlier versions named in <paramref name="versions"/> (#3089), physically, as a destroy removes a key:
  /// what ends an eager re-encryption, once nothing is sealed under them any more. A key's current version is never retired
  /// (an erasure removes it), and a version already gone is absent from the result, so retiring is idempotent. A dry run
  /// returns exactly what would be removed. Retiring a version is not an erasure and appends nothing to the erasure feed.
  /// A provider that keeps no versions refuses.
  /// </summary>
  /// <param name="versions">The versions to retire.</param>
  /// <param name="dryRun">When <see langword="true"/>, returns what would be removed and removes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The versions removed, or that would be.</returns>
  /// <exception cref="NotSupportedException">The provider keeps no key versions.</exception>
  /// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreDefaultsTests.cs</tests>
  ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(
      IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException(SubjectKeyStoreVersions.Refusal(this, "retires no key versions"));
}

/// <summary>What is said when a key store provider keeps no key versions (#3089).</summary>
internal static class SubjectKeyStoreVersions {
  /// <summary>The refusal naming <paramref name="provider"/> and what it does not do.</summary>
  internal static string Refusal(ISubjectKeyStore provider, string what) =>
    $"{TypeNameFormatter.DisplayName(provider.GetType())} {what}: it keeps one version of each key. Rotating a data key, "
    + "and retiring its earlier versions after an eager re-encryption, need a key store that keeps versions, such as the "
    + "key database or the central service.";
}
