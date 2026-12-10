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
