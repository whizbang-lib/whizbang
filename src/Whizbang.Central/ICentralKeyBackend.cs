// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// Everything the central service does with keys (#3065): get and create (batched), describe, destroy (by subject, class,
/// purpose, selector and age bound, previewed or audited), the index keys, and the erasure feed. The endpoints go through
/// it and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// Its one implementation is the key database (<see cref="KeyStoreCentralBackend"/>). Where a key's material is protected
/// is a separate choice, the key encryption key (<see cref="ICentralKeyVault"/>): the key database keeps every key wrapped
/// under it, whichever backend holds it.
/// </para>
/// <para>
/// So for every backend the key database keeps the key catalog, the erasure feed and the destroy audit, and an audited
/// destroy removes the keys, appends the erasure naming its audit record and advances the feed's head in one statement:
/// the feed stays gap-free and the audit and the feed cannot disagree, whatever holds the key encryption key, because no
/// vault takes part in a destroy.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/central-service#key-backends</docs>
/// <tests>tests/Whizbang.Central.Component.Tests/CentralEndpointsTests.cs</tests>
internal interface ICentralKeyBackend {
  /// <summary>The keys of <paramref name="refs"/>, creating each one that has none.</summary>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken);

  /// <summary>The keys of <paramref name="refs"/> that exist.</summary>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken);

  /// <summary>Every key a closed selector matches.</summary>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken);

  /// <summary>The references a selector matches, without key material.</summary>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken);

  /// <summary>What a destroy of <paramref name="selector"/> would remove; removes nothing and appends nothing.</summary>
  ValueTask<IReadOnlyList<SubjectKeyRef>> PreviewDestroyAsync(SubjectKeySelector selector, CancellationToken cancellationToken);

  /// <summary>Destroys what <paramref name="selector"/> matches and appends the erasure naming audit record <paramref name="auditId"/>, in one transaction.</summary>
  ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(SubjectKeySelector selector, long auditId, CancellationToken cancellationToken);

  /// <summary>The index keys of <paramref name="slices"/>, creating each one that has none.</summary>
  ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken);

  /// <summary>The erasure feed's head.</summary>
  ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken);

  /// <summary>The erasure feed after <paramref name="afterSequence"/>, at most <paramref name="max"/>.</summary>
  ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken);

  /// <summary>Every version of each key in <paramref name="refs"/> that exists (#3089).</summary>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken);

  /// <summary>A new current version of each key in <paramref name="refs"/> that exists (#3089).</summary>
  ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken);

  /// <summary>Destroys the named earlier versions, or previews it (#3089).</summary>
  ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun, CancellationToken cancellationToken);
}

/// <summary>
/// The key database as the central service's backend: its reads, creates and feed through the key store this service
/// resolves (the hosting service's own when it holds the role, so its cache sees every destroy), and its audited destroy
/// through <see cref="ICentralKeyDestroyer"/>.
/// </summary>
internal sealed class KeyStoreCentralBackend(ISubjectKeyStore store, ICentralKeyDestroyer destroyer) : ICentralKeyBackend {
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken) =>
    store.GetOrCreateManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken) =>
    store.GetManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken) =>
    store.GetManyAsync(selector, cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken) =>
    store.DescribeAsync(selector, cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> PreviewDestroyAsync(SubjectKeySelector selector, CancellationToken cancellationToken) =>
    store.DestroyManyAsync(selector, dryRun: true, cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(SubjectKeySelector selector, long auditId, CancellationToken cancellationToken) =>
    destroyer.DestroyAsync(selector, auditId, cancellationToken);

  public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken) =>
    store.GetOrCreateIndexKeysAsync(slices, cancellationToken);

  public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken) => store.GetErasureSequenceAsync(cancellationToken);

  public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken) =>
    store.ReadErasuresAsync(afterSequence, max, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken) =>
    store.GetKeyVersionsAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken) =>
    store.RotateManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun, CancellationToken cancellationToken) =>
    store.RetireVersionsAsync(versions, dryRun, cancellationToken);
}
