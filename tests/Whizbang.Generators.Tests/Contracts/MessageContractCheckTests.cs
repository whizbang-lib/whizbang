// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// What the build check finds: scenario rows A1 to A3, A7 to A11, C4, D9 and G1 of message contract locking.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractCheck.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractCheckTests {
  private static readonly MessageContractShape _first = new("event", [new("Total", "decimal")], []);
  private static readonly MessageContractShape _second = new("event", [new("Coupon", "string"), new("Total", "decimal")], []);

  [Test]
  public async Task AProjectThatNeverLocked_GetsOneFindingAsync() {
    // G1.
    await Assert.That(_run([_type("Cart", 1, _first), _type("Order", 1, _first)])).IsEqualTo("NeverLocked  0: 2");
  }

  [Test]
  public async Task AProjectWithoutMessages_HasNothingToLockAsync() {
    await Assert.That(_run([])).IsEqualTo("");
  }

  [Test]
  public async Task ALockedMessage_IsFineAsync() {
    // A3 and A7: what counts is the shape now, not how it got there.
    await Assert.That(_run([_type("Cart", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("");
  }

  [Test]
  public async Task AChangeUnderTheSameVersion_NamesWhatChangedAsync() {
    // A1 and C4.
    await Assert.That(_run([_type("Cart", 1, _second)], _lock("Cart", 1, _first))).IsEqualTo("Changed Cart 1: added 'Coupon' (string)");
  }

  [Test]
  public async Task ManyChanges_AreCutShortAsync() {
    var many = new MessageContractShape("event", [.. Enumerable.Range(1, 8).Select(static i => new ContractField($"F{i}", "int")), new("Total", "decimal")], []);

    await Assert.That(_run([_type("Cart", 1, many)], _lock("Cart", 1, _first)))
      .IsEqualTo("Changed Cart 1: added 'F1' (int); added 'F2' (int); added 'F3' (int); added 'F4' (int); added 'F5' (int); and 3 more");
  }

  [Test]
  public async Task ANewVersion_NeedsItsLockAsync() {
    // A2 and A8: one finding for each message that changed.
    await Assert.That(_run([_type("Cart", 2, _second), _type("Order", 2, _second), _type("Same", 1, _first)],
        _lock("Cart", 1, _first), _lock("Order", 1, _first), _lock("Same", 1, _first)))
      .IsEqualTo("NotLocked Cart 2: ; NotLocked Order 2: ");
  }

  [Test]
  public async Task ANewMessage_NeedsItsFirstLockAsync() {
    await Assert.That(_run([_type("Cart", 1, _first), _type("New", 1, _first)], _lock("Cart", 1, _first))).IsEqualTo("NotLocked New 1: ");
  }

  [Test]
  public async Task TheSameShapeUnderANewVersion_IsANewVersionAsync() {
    // A11: only its author knows the meaning changed.
    await Assert.That(_run([_type("Cart", 2, _first)], _lock("Cart", 1, _first))).IsEqualTo("NotLocked Cart 2: ");
    await Assert.That(_run([_type("Cart", 2, _first)], _lock("Cart", 1, _first), _lock("Cart", 2, _first))).IsEqualTo("");
  }

  [Test]
  [Arguments(3)]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task AVersionThatDoesNotFollow_NamesTheNextOneAsync(int version) {
    // A9.
    await Assert.That(_run([_type("Cart", version, _second)], _lock("Cart", 1, _first))).IsEqualTo($"VersionSkipped Cart {version}: 2");
  }

  [Test]
  public async Task AVersionLoweredBelowTheLatest_IsFoundAsync() {
    // A9: the type went back to version 1, so version 2's events have no type.
    await Assert.That(_run([_type("Cart", 1, _first)], _lock("Cart", 1, _first), _lock("Cart", 2, _second))).IsEqualTo("VersionGone Cart 2: Shop.Cart");
  }

  [Test]
  public async Task TwoNewVersionsAtOnce_AreInOrderTogetherAsync() {
    await Assert.That(_run([_type("Cart", 1, _first), _type("Cart", 3, _second, "CartV3"), _type("Cart", 2, _second, "CartV2")], _lock("Cart", 1, _first)))
      .IsEqualTo("NotLocked Cart 3: ; NotLocked Cart 2: ");
  }

  [Test]
  public async Task AMessageThatStartsAboveOne_IsFineOnlyWhenItsNameSaysItBeganElsewhereAsync() {
    // The earlier versions are in the assembly the first one lives in.
    var anywhere = _lock("Other", 1, _first);

    await Assert.That(_run([_type("Other", 1, _first), _type("Cart", 7, _second, key: "Cart")], anywhere)).IsEqualTo("NotLocked Cart 7: ");
    await Assert.That(_run([_type("Other", 1, _first), _type("Cart", 7, _second)], anywhere)).IsEqualTo("VersionSkipped Cart 7: 1");
  }

  [Test]
  [Arguments("")]
  [Arguments("   ")]
  [Arguments("TODO")]
  [Arguments("tbd.")]
  [Arguments("...")]
  [Arguments("Reason")]
  [Arguments("n/a")]
  [Arguments("changed")]
  public async Task AReasonThatSaysNothing_IsMissingAsync(string reason) {
    // A10.
    var cart = _type("Cart", 2, _second, reason: reason);
    var locks = new[] { _lock("Cart", 1, _first), _lock("Cart", 2, _second) };

    await Assert.That(_run([cart], locks)).IsEqualTo("ReasonMissing Cart 2: ");
    await Assert.That(_run([cart], requireReason: false, locks)).IsEqualTo("");
  }

  [Test]
  public async Task TheFirstVersion_NeedsNoReasonAsync() {
    await Assert.That(_run([_type("Cart", 1, _first, reason: "")], _lock("Cart", 1, _first))).IsEqualTo("");
  }

  [Test]
  public async Task AnEventWithoutAType_IsFound_AndACommandWithoutOneIsNotAsync() {
    // D9: events are stored for good, commands are not.
    var command = new MessageContractShape("command", [], []);

    await Assert.That(_run([_type("Kept", 1, _first)], _lock("Kept", 1, _first), _lock("Cart", 1, _first), _lock("Ship", 1, command)))
      .IsEqualTo("VersionGone Cart 1: Shop.Cart");
    await Assert.That(_run([], _lock("Cart", 1, _first))).IsEqualTo("VersionGone Cart 1: Shop.Cart");
  }

  [Test]
  public async Task AnOlderVersionWithoutAType_IsReadByALaterOneAsync() {
    await Assert.That(_run([_type("Cart", 2, _second)], _lock("Cart", 1, _first), _lock("Cart", 2, _second))).IsEqualTo("");
  }

  private static string _run(IdentifiedContract[] contracts, params MessageContractLock[] locks) => _run(contracts, requireReason: true, locks);

  private static string _run(IdentifiedContract[] contracts, bool requireReason, MessageContractLock[] locks) =>
    string.Join("; ", MessageContractCheck.Run(contracts, locks, requireReason, []).Select(static f => $"{f.Kind} {f.Message} {f.Version}: {f.Detail}"));

  private static IdentifiedContract _type(
      string message, int version, MessageContractShape shape, string? type = null, string? key = null, string reason = "Coupons were added") {
    var self = new ContractAnchor("Shop." + (type ?? message), null, []);
    return new(message, new DeclaredContract(self, key, self, version, [reason], shape));
  }

  private static MessageContractLock _lock(string message, int version, MessageContractShape shape) =>
    new(message, version, "Shop." + message, null, [], shape);
}
