// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Testing.Contracts;

/// <summary>
/// What every <see cref="ISubjectKeyStore"/> provider owes a selector's age bound (#3009): it is honored or it is
/// refused, never dropped. A retention sweep selects the keys older than a period with
/// <see cref="SubjectKeySelector.CreatedBefore"/>; a provider that ignored the bound would erase every key of the class
/// and purpose, whatever its age. Each provider's test project inherits this class, so a new provider, or a new wire
/// path in front of one, is held to it. The store is exercised as a service resolves it, through
/// <see cref="DataProtectionServiceCollectionExtensions.AddWhizbangSubjectKeyStore"/>.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#an-age-bound-is-honored-or-refused</docs>
[Category("DataProtection")]
public abstract class SubjectKeyStoreContractTests {
  private const string DATA_CLASS = "PersonalData";

  /// <summary>Creates an empty store over the provider under test.</summary>
  /// <returns>The provider's store.</returns>
  protected abstract Task<ISubjectKeyStore> CreateStoreAsync();

  /// <summary>Moves the clock the store dates keys on forward by <paramref name="by"/>.</summary>
  /// <param name="by">How far.</param>
  /// <returns>A task.</returns>
  protected abstract Task AdvanceAsync(TimeSpan by);

  /// <summary>The time on the clock the store dates keys on.</summary>
  protected abstract DateTimeOffset Now { get; }

  // Whether the keys are exactly the expected ones, in any order (no structural comparison: this assembly is AOT-checked).
  private static bool _same(IEnumerable<SubjectKeyRef> actual, params SubjectKeyRef[] expected) {
    List<SubjectKeyRef> found = [.. actual];
    return found.Count == expected.Length && new HashSet<SubjectKeyRef>(found).SetEquals(expected);
  }

  /// <summary>
  /// An older and a newer key of one class and purpose: a provider that supports the bound selects only the older one in
  /// every selector operation and records the bound and the origin in its feed; one that does not is refused each of
  /// them, and both keys stay.
  /// </summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task AnAgeBound_IsHonoredOrRefused_NeverDroppedAsync() {
    var provider = await CreateStoreAsync();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => provider);
    await using var host = services.BuildServiceProvider();
    var store = host.GetRequiredService<ISubjectKeyStore>();
    SubjectKeyRef older = new((Guid)TrackedGuid.New(), DATA_CLASS);
    SubjectKeyRef newer = new((Guid)TrackedGuid.New(), DATA_CLASS);
    await store.GetOrCreateManyAsync([older]);
    await AdvanceAsync(TimeSpan.FromDays(30));
    var bound = Now;
    await store.GetOrCreateManyAsync([newer]);
    var everything = new SubjectKeySelector { Classes = [DATA_CLASS], Purposes = [null] };
    var aged = everything with { CreatedBefore = bound, Origin = SubjectErasureOrigin.Retention };

    await Assert.That(store.SupportsCreatedBefore).IsEqualTo(provider.SupportsCreatedBefore);
    if (!store.SupportsCreatedBefore) {
      await Assert.That(async () => await store.DescribeAsync(aged)).Throws<NotSupportedException>();
      await Assert.That(async () => await store.GetManyAsync(aged)).Throws<NotSupportedException>();
      await Assert.That(async () => await store.DestroyManyAsync(aged, dryRun: true)).Throws<NotSupportedException>();
      await Assert.That(async () => await store.DestroyManyAsync(aged)).Throws<NotSupportedException>();
      await Assert.That(_same(await store.DescribeAsync(everything), older, newer)).IsTrue()
        .Because("a bound the provider cannot apply erases nothing");
      return;
    }

    var described = await store.DescribeAsync(aged);
    var fetched = await store.GetManyAsync(aged);
    var preview = await store.DestroyManyAsync(aged, dryRun: true);
    var heldAfterPreview = await store.DescribeAsync(everything);
    var removed = await store.DestroyManyAsync(aged);
    var entry = (await store.ReadErasuresAsync(0, 10)).Single();

    await Assert.That(_same(described, older)).IsTrue();
    await Assert.That(_same(fetched.Keys, older)).IsTrue();
    await Assert.That(_same(preview, older)).IsTrue();
    await Assert.That(_same(heldAfterPreview, older, newer)).IsTrue();
    await Assert.That(_same(removed, older)).IsTrue();
    await Assert.That(_same(await store.DescribeAsync(everything), newer)).IsTrue()
      .Because("a key created at the bound or after it is younger, and stays");
    await Assert.That(entry.Selector.CreatedBefore).IsEqualTo(bound);
    await Assert.That(entry.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
  }
}
