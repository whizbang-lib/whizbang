// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2773: a read model's name resolves to its store, a store resolves to itself, and a store resolves back to the name
/// its indexes are named after.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveStoreNames.cs</code-under-test>
public class PerspectiveStoreNamesTests {
  [Test]
  public async Task AReadModelsName_ResolvesToItsStore_AndAStoreToItselfAsync() {
    await Assert.That(PerspectiveStoreNames.Of("wh_per_order")).IsEqualTo("wh_per_order__store");
    await Assert.That(PerspectiveStoreNames.Of("wh_per_order__store")).IsEqualTo("wh_per_order__store");
  }

  [Test]
  public async Task ANameTooLongForItsSuffix_IsShortenedToTheLimit_WithADigestAsync() {
    var store = PerspectiveStoreNames.Of("wh_per_" + new string('x', 56));

    await Assert.That(store.Length).IsEqualTo(63);
    await Assert.That(store).DoesNotEndWith(PerspectiveStoreNames.STORE_SUFFIX);
    await Assert.That(store[54]).IsEqualTo('_');
  }

  [Test]
  public async Task AStore_ResolvesBackToItsReadModelsName_AndAnyOtherNameToItselfAsync() {
    await Assert.That(PerspectiveStoreNames.ContractOf("wh_per_order__store")).IsEqualTo("wh_per_order");
    await Assert.That(PerspectiveStoreNames.ContractOf("wh_per_order")).IsEqualTo("wh_per_order");
  }

  [Test]
  public async Task ABlankName_IsRefusedAsync() {
    await Assert.That(() => PerspectiveStoreNames.Of(" ")).Throws<ArgumentException>();
    await Assert.That(() => PerspectiveStoreNames.ContractOf("")).Throws<ArgumentException>();
  }
}
