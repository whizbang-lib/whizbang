// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Tests.Locks;
using Whizbang.Testing.Contracts;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// An age bound fails closed (#3009): a key store provider supports <see cref="SubjectKeySelector.CreatedBefore"/> only
/// when it says so, the store a service resolves refuses an age-bound selector for a provider that does not before the
/// provider is asked anything, and a retention sweep refuses to run over one. A provider written before the bound
/// existed, or one that forgets it, therefore erases nothing rather than everything.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ISubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/DataProtectionServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectRetentionSweeper.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#an-age-bound-is-honored-or-refused</docs>
public class SubjectKeyStoreAgeBoundTests {
  private static readonly SubjectKeySelector _aged = new() { Classes = [DataClass.PersonalData], CreatedBefore = DateTimeOffset.MaxValue };

  [Test]
  public async Task AProviderThatDoesNotSayItSupportsTheBound_IsNeverGivenOne_ByTheStoreAServiceResolvesAsync() {
    var provider = new AgeBlindKeyStore();
    var key = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData);
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => provider);
    await using var host = services.BuildServiceProvider();
    var store = host.GetRequiredService<ISubjectKeyStore>();
    await store.GetOrCreateManyAsync([key]);

    await Assert.That(store.SupportsCreatedBefore).IsFalse().Because("a provider supports the bound only when it says so");
    await Assert.That(async () => await store.DescribeAsync(_aged)).Throws<NotSupportedException>()
      .WithMessageContaining(nameof(AgeBlindKeyStore));
    await Assert.That(async () => await store.GetManyAsync(_aged)).Throws<NotSupportedException>();
    await Assert.That(async () => await store.DestroyManyAsync(_aged, dryRun: true)).Throws<NotSupportedException>();
    await Assert.That(async () => await store.DestroyManyAsync(_aged)).Throws<NotSupportedException>();
    await Assert.That(provider.SelectorCalls).IsEqualTo(0).Because("the provider would have dropped the bound, so it is never asked");
    await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Classes = [DataClass.PersonalData] })).IsEquivalentTo([key])
      .Because("a selector with no age bound is the provider's to answer as before");
    await Assert.That(provider.SelectorCalls).IsEqualTo(1);
  }

  [Test]
  public async Task ARetentionSweep_OverAProviderThatCannotApplyTheBound_RefusesToRun_DryRunOrNotAsync() {
    var provider = new AgeBlindKeyStore();
    await provider.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData)]);
    var options = new SubjectRetentionOptions();
    options.Policies.Add(new SubjectRetentionPolicy(DataClass.PersonalData, null, TimeSpan.FromDays(30)));
    var kit = new LockTestKit();
    // Built over the provider directly, with no registered store in front of it: the sweeper asks for itself.
    var sweeper = new SubjectRetentionSweeper(provider, new SubjectEraser(provider, null, null), kit.Locks, Options.Create(options), kit.Time, null);

    await Assert.That(async () => await sweeper.SweepAsync(dryRun: true)).Throws<NotSupportedException>();
    await Assert.That(async () => await sweeper.SweepAsync()).Throws<NotSupportedException>();
    await Assert.That(provider.SelectorCalls).IsEqualTo(0);
    await Assert.That(provider.Inner.Held.Count).IsEqualTo(1).Because("nothing was erased");
    var next = await kit.Locks.AcquireSessionAsync<SubjectRetentionSweepLock>(SubjectRetentionSweepLock.KEY);
    await next.DisposeAsync();
  }

  [Test]
  public async Task AProviderThatSupportsTheBound_IsGivenIt_UnchangedAsync() {
    var provider = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => provider);
    await using var host = services.BuildServiceProvider();
    var store = host.GetRequiredService<ISubjectKeyStore>();

    await store.DescribeAsync(_aged);

    await Assert.That(store.SupportsCreatedBefore).IsTrue();
    await Assert.That(provider.Described.Single().CreatedBefore).IsEqualTo(DateTimeOffset.MaxValue);
    await Assert.That(async () => await store.DescribeAsync(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>A provider written before the age bound existed: it answers every selector by its axes alone.</summary>
  internal sealed class AgeBlindKeyStore : ISubjectKeyStore {
    public FakeSubjectKeyStore Inner { get; } = new();

    /// <summary>How many selector operations reached the provider.</summary>
    public int SelectorCalls { get; private set; }

    private SubjectKeySelector _blind(SubjectKeySelector selector) {
      SelectorCalls++;
      return selector with { CreatedBefore = null };
    }

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      Inner.GetOrCreateManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      Inner.GetManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      Inner.GetManyAsync(_blind(selector), cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      Inner.DescribeAsync(_blind(selector), cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      Inner.DestroyManyAsync(_blind(selector), dryRun, cancellationToken);

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) => Inner.GetErasureSequenceAsync(cancellationToken);

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      Inner.ReadErasuresAsync(afterSequence, max, cancellationToken);
  }
}

/// <summary>The age-bound contract, over a provider that supports the bound.</summary>
[InheritsTests]
public sealed class InMemorySubjectKeyStoreContractTests : SubjectKeyStoreContractTests {
  private readonly FakeSubjectKeyStore _store = new();

  protected override DateTimeOffset Now => _store.Now;

  protected override Task<ISubjectKeyStore> CreateStoreAsync() => Task.FromResult<ISubjectKeyStore>(_store);

  protected override Task AdvanceAsync(TimeSpan by) {
    _store.Now += by;
    _store.ErasedAt = _store.Now;
    return Task.CompletedTask;
  }
}

/// <summary>The age-bound contract, over a provider that does not support the bound: every bound is refused.</summary>
[InheritsTests]
public sealed class AgeBlindSubjectKeyStoreContractTests : SubjectKeyStoreContractTests {
  private readonly SubjectKeyStoreAgeBoundTests.AgeBlindKeyStore _store = new();

  protected override DateTimeOffset Now => _store.Inner.Now;

  // #3089: written before versions, it keeps one version of each key.
  protected override bool KeepsKeyVersions => false;

  protected override Task<ISubjectKeyStore> CreateStoreAsync() => Task.FromResult<ISubjectKeyStore>(_store);

  protected override Task AdvanceAsync(TimeSpan by) {
    _store.Inner.Now += by;
    return Task.CompletedTask;
  }
}
