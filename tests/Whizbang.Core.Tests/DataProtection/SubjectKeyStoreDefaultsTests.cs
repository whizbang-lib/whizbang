// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for the single-key operations <see cref="ISubjectKeyStore"/> defines over its bulk ones.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ISubjectKeyStore.cs</code-under-test>
public class SubjectKeyStoreDefaultsTests {
  private static readonly Guid _subject = Guid.CreateVersion7();

  [Test]
  public async Task GetOrCreate_ThenTryGet_ReturnTheSameKey_AndTryGetOfAMissingKeyIsNullAsync() {
    ISubjectKeyStore store = new FakeSubjectKeyStore();
    var reference = new SubjectKeyRef(_subject, DataClass.PersonalData);

    var created = await store.GetOrCreateAsync(reference);

    await Assert.That(await store.TryGetAsync(reference)).IsSameReferenceAs(created);
    await Assert.That(await store.TryGetAsync(new SubjectKeyRef(_subject, DataClass.Health))).IsNull();
  }

  [Test]
  public async Task DestroyPurpose_DestroyClass_DestroyAll_PassTheNarrowestSelector_AndTheDryRunFlagAsync() {
    var fake = new FakeSubjectKeyStore();
    ISubjectKeyStore store = fake;
    var marketing = new SubjectKeyRef(_subject, DataClass.PersonalData, "Marketing");
    var personal = new SubjectKeyRef(_subject, DataClass.PersonalData);
    var financial = new SubjectKeyRef(_subject, DataClass.Financial);
    await store.GetOrCreateManyAsync([marketing, personal, financial]);

    var preview = await store.DestroyPurposeAsync(_subject, DataClass.PersonalData, "Marketing", dryRun: true);
    var purpose = await store.DestroyPurposeAsync(_subject, DataClass.PersonalData, "Marketing");
    var byClass = await store.DestroyAsync(_subject, DataClass.PersonalData);
    var all = await store.DestroyAllAsync(_subject);

    await Assert.That(preview).IsEquivalentTo([marketing]);
    await Assert.That(fake.Destroyed[0].DryRun).IsTrue();
    await Assert.That(purpose).IsEquivalentTo([marketing]);
    await Assert.That(byClass).IsEquivalentTo([personal]);
    await Assert.That(all).IsEquivalentTo([financial]);
    await Assert.That(fake.Held.Count).IsEqualTo(0);
  }

  [Test]
  public async Task DestroyPurpose_RefusesAnEmptyPurposeAsync() {
    ISubjectKeyStore store = new FakeSubjectKeyStore();

    await Assert.That(async () => await store.DestroyPurposeAsync(_subject, DataClass.PersonalData, "")).Throws<ArgumentException>();
  }

  [Test]
  public async Task AStoreThatHoldsNoIndexKeys_RefusesThem_NamingWhyAsync() {
    ISubjectKeyStore store = new NoIndexKeys();

    await Assert.That(async () => await store.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice("Other", null)]))
      .Throws<NotSupportedException>().WithMessageContaining("Indexed = true");
  }

  /// <summary>A store that implements only the required operations.</summary>
  /// <summary>
  /// #3089: a provider that keeps one version of each key answers every version a read needs with the current one, and
  /// refuses to rotate or retire, naming itself and what it lacks.
  /// </summary>
  [Test]
  public async Task AProviderThatKeepsOneVersion_ReadsItsCurrentVersion_AndRefusesRotationAndRetirementAsync() {
    var fake = new FakeSubjectKeyStore();
    ISubjectKeyStore store = new OneVersion(fake);
    var reference = new SubjectKeyRef(_subject, DataClass.PersonalData);
    var created = await store.GetOrCreateAsync(reference);

    var versions = await store.GetKeyVersionsAsync([reference, new SubjectKeyRef(_subject, DataClass.Health)]);

    await Assert.That(versions.Keys).IsEquivalentTo([reference]);
    await Assert.That(versions[reference].Single()).IsSameReferenceAs(created);
    await Assert.That(async () => await store.RotateManyAsync([reference])).Throws<NotSupportedException>()
      .WithMessageContaining("OneVersion rotates no keys");
    await Assert.That(async () => await store.RetireVersionsAsync([new SubjectKeyVersion(reference, 1)])).Throws<NotSupportedException>()
      .WithMessageContaining("OneVersion retires no key versions");
  }

  // The bulk operations only, over a store that holds keys: what a provider written before versions looks like.
  private sealed class OneVersion(FakeSubjectKeyStore inner) : ISubjectKeyStore {
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      inner.GetOrCreateManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      inner.GetManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      inner.GetManyAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      inner.DescribeAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.DestroyManyAsync(selector, dryRun, cancellationToken);

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) => inner.GetErasureSequenceAsync(cancellationToken);

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      inner.ReadErasuresAsync(afterSequence, max, cancellationToken);
  }

  private sealed class NoIndexKeys : ISubjectKeyStore {
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
