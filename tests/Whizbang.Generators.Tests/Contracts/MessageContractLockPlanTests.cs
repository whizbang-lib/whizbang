// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// What the lock command writes, before anything is written: scenario rows A8, B1, B2, B4, B6 and G1 of message contract
/// locking. Whether a version was released is Git's to say, and is asked where the files are written.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractLockPlan.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractLockPlanTests {
  private static readonly MessageContractShape _first = new("event", [new("Total", "decimal")], []);
  private static readonly MessageContractShape _second = new("event", [new("Coupon", "string"), new("Total", "decimal")], []);

  [Test]
  public async Task TheFirstLock_WritesEveryMessageAsync() {
    // G1.
    await Assert.That(_plan(ContractLockMode.New, [_type("Order", 1, _first), _type("Cart", 1, _first)]))
      .IsEqualTo("Add Cart/v1.json; Add Order/v1.json");
  }

  [Test]
  public async Task New_WritesOneVersionForEachMessageThatChanged_AndTouchesNoOtherFileAsync() {
    // A8 and B2.
    await Assert.That(_plan(ContractLockMode.New, [_type("Cart", 2, _second), _type("Order", 2, _second), _type("Same", 1, _first)],
        _lock("Cart", 1, _first), _lock("Order", 1, _first), _lock("Same", 1, _first)))
      .IsEqualTo("Add Cart/v2.json; Add Order/v2.json");
  }

  [Test]
  public async Task NothingChanged_WritesNothingAsync() {
    // B6.
    await Assert.That(_plan(ContractLockMode.New, [_type("Cart", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("");
    await Assert.That(_plan(ContractLockMode.Update, [_type("Cart", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("");
    await Assert.That(_plan(ContractLockMode.New, [])).IsEqualTo("");
  }

  [Test]
  public async Task New_RefusesAChangeUnderALockedVersion_AsAWholeAsync() {
    // The change needs a version of its own first, and the other message waits with it: nothing is half written.
    await Assert.That(_plan(ContractLockMode.New, [_type("Cart", 1, _second), _type("Order", 1, _first)], _lock("Cart", 1, _first)))
      .IsEqualTo("refused: Changed Cart 1");
  }

  [Test]
  public async Task Update_RewritesWhatChanged_AndLeavesNewVersionsForNewAsync() {
    // B1. A new message beside it is no reason to refuse; the next build still asks for its lock.
    await Assert.That(_plan(ContractLockMode.Update, [_type("Cart", 2, _second), _type("Order", 1, _first)], _lock("Cart", 1, _first), _lock("Cart", 2, _first)))
      .IsEqualTo("Rewrite Cart/v2.json");
    await Assert.That(_plan(ContractLockMode.Update, [_type("Order", 1, _first)])).IsEqualTo("");
  }

  [Test]
  public async Task Update_RefreshesLabelsThatChanged_AndNewLeavesThemAsync() {
    // A better reason, or a type renamed since, isn't a change to the message.
    var renamed = _type("Cart", 1, _first, type: "Basket", pin: "aaaaaaaa-0000-0000-0000-000000000001");

    await Assert.That(_plan(ContractLockMode.Update, [renamed], _lock("Cart", 1, _first))).IsEqualTo("Refresh Cart/v1.json");
    await Assert.That(_plan(ContractLockMode.New, [renamed], _lock("Cart", 1, _first))).IsEqualTo("");
  }

  [Test]
  [Arguments(ContractLockMode.New)]
  [Arguments(ContractLockMode.Update)]
  public async Task WhatNoLockCanPutRight_IsRefusedByBothAsync(ContractLockMode mode) {
    await Assert.That(_plan(mode, [_type("Cart", 3, _second), _type("Order", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("refused: VersionSkipped Cart 3");
    await Assert.That(_plan(mode, [_type("Cart", 2, _second, reason: "todo")], _lock("Cart", 1, _first))).IsEqualTo("refused: ReasonMissing Cart 2");
    await Assert.That(_plan(mode, [_type("Order", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("refused: VersionGone Cart 1");
  }

  [Test]
  public async Task TheContent_IsTheLockOfWhatWasCompiledAsync() {
    var plan = MessageContractLockPlan.For(
      [_type("Cart", 2, _second, "CartV2", "Coupons were added", "p")], _set(_lock("Cart", 1, _first)), ContractLockMode.New, true);

    await Assert.That(MessageContractLock.Parse(plan.Writes[0].Content, out _))
      .IsEqualTo(new MessageContractLock("Cart", 2, "Shop.CartV2", "p", ["Coupons were added"], _second));
  }

  [Test]
  public async Task AMessage_StaysInTheFolderItHas_AndTwoThatDifferByCaseGetTwoAsync() {
    // C13.
    var set = MessageContractLockSet.Read([KeyValuePair.Create("/p/.whizbang/contracts/odd folder/v1.json", _lock("Cart", 1, _first).ToJson())]);
    var kept = MessageContractLockPlan.For([_type("Cart", 2, _second)], set, ContractLockMode.New, true);
    var both = MessageContractLockPlan.For([_type("Cart", 1, _first), _type("cart", 1, _first)], _set(), ContractLockMode.New, true);

    await Assert.That(kept.Writes[0].File).IsEqualTo("odd folder/v2.json");
    await Assert.That(both.Writes[0].File).IsEqualTo("Cart/v1.json");
    await Assert.That(both.Writes[1].File).StartsWith("cart~");
  }

  private static string _plan(ContractLockMode mode, IdentifiedContract[] contracts, params MessageContractLock[] locks) {
    var plan = MessageContractLockPlan.For(contracts, _set(locks), mode, requireReason: true);
    return string.Join("; ", plan.Writes.Select(static w => $"{w.Kind} {w.File}")
      .Concat(plan.Refused.Select(static f => $"refused: {f.Kind} {f.Message} {f.Version}")));
  }

  private static MessageContractLockSet _set(params MessageContractLock[] locks) =>
    MessageContractLockSet.Read(locks.Select(static l => KeyValuePair.Create($"/p/.whizbang/contracts/{l.Message}/v{l.Version}.json", l.ToJson())));

  private static IdentifiedContract _type(
      string message, int version, MessageContractShape shape, string? type = null, string reason = "Because", string? pin = null) {
    var self = new ContractAnchor("Shop." + (type ?? message), pin, []);
    return new(message, new DeclaredContract(self, null, self, version, [reason], shape));
  }

  private static MessageContractLock _lock(string message, int version, MessageContractShape shape) =>
    new(message, version, "Shop." + message, null, ["Because"], shape);
}
