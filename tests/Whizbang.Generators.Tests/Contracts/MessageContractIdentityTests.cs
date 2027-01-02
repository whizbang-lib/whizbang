// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// Which message and version a type is, through renames, moves, swaps and copied ids: scenario rows D1, D3 to D5, D7, D8
/// and D10 of message contract locking.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractIdentity.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractIdentityTests {
  private const string PIN_A = "aaaaaaaa-0000-0000-0000-000000000001";
  private const string PIN_B = "bbbbbbbb-0000-0000-0000-000000000002";
  private static readonly MessageContractShape _shape = new("event", [], []);

  [Test]
  public async Task AMessageNeverLocked_IsNamedAfterItsTypeAsync() {
    await Assert.That(_resolve([_type("Shop.Cart")])).IsEqualTo("Shop.Cart v1 = Shop.Cart");
  }

  [Test]
  public async Task AnExplicitName_IsTheKeyAsync() {
    await Assert.That(_resolve([_type("Shop.Cart", key: "cart")])).IsEqualTo("cart v1 = Shop.Cart");
  }

  [Test]
  public async Task ATypePointedAt_GivesItsOwnKey_HoweverItIsNamedAsync() {
    // D3: a name and a type for the same message are the same key.
    var cart = _type("Shop.Cart", PIN_A);

    await Assert.That(_resolve([cart, _type("Shop.CartV2", PIN_B, version: 2, anchor: cart.Self)]))
      .IsEqualTo("Shop.Cart v1 = Shop.Cart; Shop.Cart v2 = Shop.CartV2");
    await Assert.That(_resolve([cart, _type("Shop.CartV2", PIN_B, version: 2, key: "Shop.Cart")]))
      .IsEqualTo("Shop.Cart v1 = Shop.Cart; Shop.Cart v2 = Shop.CartV2");
  }

  [Test]
  public async Task ARenamedType_KeepsItsKey_ByPinnedIdAsync() {
    // D1.
    await Assert.That(_resolve([_type("Store.Basket", PIN_A)], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Store.Basket");
  }

  [Test]
  public async Task APinnedId_IsTheSameInAnyCaseAsync() {
    await Assert.That(_resolve([_type("Store.Basket", PIN_A.ToUpperInvariant())], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Store.Basket");
  }

  [Test]
  public async Task ARenamedType_KeepsItsKey_ByAFormerNameTheLedgerRecordsAsync() {
    // The lock was written before the type was pinned, so only the ledger knows its old name.
    await Assert.That(_resolve([_type("Store.Basket", PIN_A, formerNames: ["Shop.Cart"])], _lock("Shop.Cart", 1, "Shop.Cart")))
      .IsEqualTo("Shop.Cart v1 = Store.Basket");
  }

  [Test]
  public async Task AFormerNameWithItsAssembly_IsTheSameNameAsync() {
    await Assert.That(_resolve([_type("Store.Basket", PIN_A, formerNames: ["Shop.Cart, Old.Contracts"])], _lock("Shop.Cart", 1, "Shop.Cart")))
      .IsEqualTo("Shop.Cart v1 = Store.Basket");
  }

  [Test]
  public async Task ANewerVersionOfARenamedType_FollowsItAsync() {
    var basket = _type("Store.Basket", PIN_A);

    await Assert.That(_resolve([basket, _type("Store.BasketV2", PIN_B, version: 2, anchor: basket.Self)], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Store.Basket; Shop.Cart v2 = Store.BasketV2");
  }

  [Test]
  public async Task TwoTypesThatSwapNames_EachKeepTheirOwnHistoryAsync() {
    // D7: what is now called A is the message B, and the other way round.
    await Assert.That(_resolve([_type("Shop.A", PIN_B, formerNames: ["Shop.B"]), _type("Shop.B", PIN_A, formerNames: ["Shop.A"])],
        _lock("Shop.A", 1, "Shop.A", PIN_A), _lock("Shop.B", 1, "Shop.B", PIN_B)))
      .IsEqualTo("Shop.B v1 = Shop.A; Shop.A v1 = Shop.B");
  }

  [Test]
  public async Task ATypeThatTakesTheOldNameOfARenamedOne_IsAnotherMessage_ButNeedsAnotherKeyAsync() {
    // D8 while the first message lives on under its new name.
    await Assert.That(_resolve([_type("Store.Basket", PIN_A), _type("Shop.Cart", PIN_B)], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Store.Basket; PinnedIdDiffers Shop.Cart (Shop.Cart)");
    await Assert.That(_resolve([_type("Store.Basket", PIN_A), _type("Shop.Cart", PIN_B, key: "new-cart")], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Store.Basket; new-cart v1 = Shop.Cart");
  }

  [Test]
  public async Task ATypeNamedLikeALockedKey_WhoseTypeWasLockedUnderANewerName_IsNotThatMessageAsync() {
    // D8 once the rename was locked: only the key still says Shop.Cart, and the newcomer must not inherit it.
    await Assert.That(_resolve([_type("Shop.Cart", PIN_B)], _lock("Shop.Cart", 1, "Store.Basket", PIN_A)))
      .IsEqualTo("PinnedIdDiffers Shop.Cart (Shop.Cart)");
  }

  [Test]
  public async Task APinnedIdChangedOrRemoved_IsAnErrorAsync() {
    // D8 and D10: the name of a locked message, without its id.
    var locked = _lock("Shop.Cart", 1, "Shop.Cart", PIN_A);

    await Assert.That(_resolve([_type("Shop.Cart", PIN_B)], locked)).IsEqualTo("PinnedIdDiffers Shop.Cart (Shop.Cart)");
    await Assert.That(_resolve([_type("Shop.Cart")], locked)).IsEqualTo("PinnedIdDiffers Shop.Cart (Shop.Cart)");
  }

  [Test]
  public async Task APinnedIdAddedLater_IsFineAsync() {
    await Assert.That(_resolve([_type("Shop.Cart", PIN_A)], _lock("Shop.Cart", 1, "Shop.Cart"))).IsEqualTo("Shop.Cart v1 = Shop.Cart");
  }

  [Test]
  public async Task APinnedIdCopiedOntoASecondType_IsAnErrorOnBothAsync() {
    // D10: nothing says which of them has the history.
    await Assert.That(_resolve([_type("Shop.Cart", PIN_A), _type("Shop.Copy", PIN_A)]))
      .IsEqualTo("PinnedIdShared Shop.Cart (Shop.Copy); PinnedIdShared Shop.Copy (Shop.Cart)");
  }

  [Test]
  public async Task TwoTypesThatClaimOneVersion_IsAnErrorOnBothAsync() {
    // D4.
    var cart = _type("Shop.Cart");

    await Assert.That(_resolve([cart, _type("Shop.Other", key: "Shop.Cart"), _type("Shop.V2", version: 2, anchor: cart.Self)]))
      .IsEqualTo("Shop.Cart v2 = Shop.V2; VersionClaimedTwice Shop.Cart (Shop.Other); VersionClaimedTwice Shop.Other (Shop.Cart)");
  }

  [Test]
  public async Task AKeyChangedOnALockedMessage_IsAnErrorAsync() {
    // D5: found by its pinned id, and by its name when it has none.
    await Assert.That(_resolve([_type("Shop.Cart", PIN_A, key: "basket")], _lock("cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("KeyChanged Shop.Cart (cart)");
    await Assert.That(_resolve([_type("Shop.Cart", key: "basket")], _lock("cart", 1, "Shop.Cart")))
      .IsEqualTo("KeyChanged Shop.Cart (cart)");
  }

  [Test]
  public async Task AKeyNamedWhenTheLockAlreadyHasIt_IsNoChangeAsync() {
    await Assert.That(_resolve([_type("Shop.Cart", PIN_A, key: "Shop.Cart")], _lock("Shop.Cart", 1, "Shop.Cart", PIN_A)))
      .IsEqualTo("Shop.Cart v1 = Shop.Cart");
  }

  [Test]
  public async Task TypesThatPointAtEachOther_AreAnErrorAsync() {
    // D5.
    await Assert.That(_resolve([new DeclaredContract(new("Shop.A", null, []), null, null, 2, [], _shape)])).IsEqualTo("Loop Shop.A ()");
  }

  // The identified types, then the errors, in the order the types were given.
  private static string _resolve(DeclaredContract[] contracts, params MessageContractLock[] locks) {
    var (identified, errors) = MessageContractIdentity.Resolve(contracts, locks);
    return string.Join("; ", identified.Select(static i => $"{i.Message} v{i.Contract.Version} = {i.Contract.Self.Type}")
      .Concat(errors.Select(static e => $"{e.Problem} {e.Contract.Self.Type} ({e.Other})")));
  }

  private static DeclaredContract _type(
      string type, string? pin = null, int version = 1, string? key = null, ContractAnchor? anchor = null, string[]? formerNames = null) {
    var self = new ContractAnchor(type, pin, formerNames ?? []);
    return new(self, key, anchor ?? self, version, [], _shape);
  }

  private static MessageContractLock _lock(string message, int version, string type, string? pin = null) =>
    new(message, version, type, pin, [], _shape);
}
