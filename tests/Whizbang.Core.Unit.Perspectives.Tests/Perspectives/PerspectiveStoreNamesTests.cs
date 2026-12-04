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

  /// <summary>
  /// #2799: a store shortened with a digest carries no suffix to strip, so the read model's name is resolved from what
  /// the generated code registered, never derived from the store's name.
  /// </summary>
  [Test]
  public async Task AReadModelOver56Bytes_ResolvesBothWays_FromItsRegisteredNamesAsync() {
    var contract = "wh_per_" + new string('r', 50);
    var store = PerspectiveStoreNames.Of(contract);
    PerspectiveStoreNames.Register(contract, store);

    await Assert.That(PerspectiveStoreNames.ContractOf(store)).IsEqualTo(contract)
      .Because("the store's indexes, side tables and schema key are named after the read model");
    await Assert.That(PerspectiveStoreNames.Of(contract)).IsEqualTo(store);
    await Assert.That(PerspectiveStoreNames.Of(store)).IsEqualTo(store)
      .Because("a registered store is already a store, although its name does not end in the suffix");
  }

  /// <summary>#2799: the generated name is the one recorded, whatever the rule would derive from the read model's.</summary>
  [Test]
  public async Task ARegisteredStore_IsTheOneResolved_ForItsReadModelAsync() {
    PerspectiveStoreNames.Register("wh_per_registered_order", "wh_per_registered_order_rows");

    await Assert.That(PerspectiveStoreNames.Of("wh_per_registered_order")).IsEqualTo("wh_per_registered_order_rows");
    await Assert.That(PerspectiveStoreNames.ContractOf("wh_per_registered_order_rows")).IsEqualTo("wh_per_registered_order");
  }

  [Test]
  public async Task ABlankRegistration_IsRefusedAsync() {
    await Assert.That(() => PerspectiveStoreNames.Register(" ", "wh_per_x__store")).Throws<ArgumentException>();
    await Assert.That(() => PerspectiveStoreNames.Register("wh_per_x", "")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ABlankName_IsRefusedAsync() {
    await Assert.That(() => PerspectiveStoreNames.Of(" ")).Throws<ArgumentException>();
    await Assert.That(() => PerspectiveStoreNames.ContractOf("")).Throws<ArgumentException>();
  }
}
