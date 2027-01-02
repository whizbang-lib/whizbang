// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>An event's class may be deleted once its removal is recorded. What it was stays locked.</summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractRemoval.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractRemovalTests {
  private static readonly MessageContractShape _shape = new("event", [new("Total", "decimal")], []);
  private static readonly MessageContractRemoval _removal = new("Shop.Cart", 2, "Carts are \"baskets\" now");

  [Test]
  public async Task TheFile_IsPlain_AndReadsBackAsync() {
    await Assert.That(_removal.ToJson()).IsEqualTo("{\n  \"format\": 1,\n  \"message\": \"Shop.Cart\",\n  \"version\": 2,\n  \"reason\": \"Carts are \\\"baskets\\\" now\"\n}\n");
    await Assert.That(MessageContractRemoval.Parse(_removal.ToJson(), out var problem)).IsEqualTo(_removal);
    await Assert.That(problem).IsEqualTo(ContractLockProblem.None);
  }

  [Test]
  [Arguments("", ContractLockProblem.Empty)]
  [Arguments("<<<<<<< HEAD\n{}", ContractLockProblem.Conflict)]
  [Arguments("{ \"format\": 1, \"message\": \"Shop.Cart\", \"version\": 2 }", ContractLockProblem.Malformed)]
  [Arguments("{ \"format\": 1, \"message\": \"Shop.Cart\", \"version\": 2, \"reason\": \" \" }", ContractLockProblem.Malformed)]
  [Arguments("{ \"format\": 2, \"message\": \"Shop.Cart\" }", ContractLockProblem.NewerFormat)]
  public async Task AFileThatCanNotBeUsed_SaysWhyAsync(string text, ContractLockProblem expected) {
    await Assert.That(MessageContractRemoval.Parse(text, out var problem)).IsNull();
    await Assert.That(problem).IsEqualTo(expected);
  }

  [Test]
  public async Task ASet_HoldsTheRemovalsBesideTheLocks_AndReportsAnUnusableOneAsync() {
    var set = MessageContractLockSet.Read([
      _file("v2.json", new MessageContractLock("Shop.Cart", 2, "Shop.Cart", null, [], _shape).ToJson()), _file("removed.json", _removal.ToJson()),
      KeyValuePair.Create("/p/.whizbang/contracts/Shop.Pay/removed.json", ""), KeyValuePair.Create("/p/removed.json", "not ours")]);

    await Assert.That(set.Locks.Count).IsEqualTo(1);
    await Assert.That(set.Removed).IsEquivalentTo([_removal]);
    await Assert.That(set.Unusable).IsEquivalentTo([new UnusableLock("/p/.whizbang/contracts/Shop.Pay/removed.json", ContractLockProblem.Empty)]);
  }

  [Test]
  public async Task ARemovedEvent_NeedsNoClass_AndMayNotHaveOneAsync() {
    await Assert.That(_run([], 2, removed: 2)).IsEqualTo("");
    await Assert.That(_run([], 3, removed: 2)).IsEqualTo("VersionGone Shop.Cart 3: Shop.Cart").Because("the removal was of an earlier version, and another was locked since");
    await Assert.That(_run([2], 2, removed: 2)).IsEqualTo("RemovedButThere Shop.Cart 2: Carts are \"baskets\" now");
    await Assert.That(_run([2, 3], 3, removed: 2)).IsEqualTo("RemovedButThere Shop.Cart 2: Carts are \"baskets\" now");
  }

  [Test]
  public async Task ARemoval_CountsOnlyUpToItsVersion_AndOnlyForItsOwnMessageAsync() {
    await Assert.That(_run([3], 3, removed: 2)).IsEqualTo("").Because("version 3 was locked after the removal, and has its class");
    await Assert.That(_run([0], 2, removed: 2)).IsEqualTo("VersionSkipped Shop.Cart 0: 3").Because("a version below 1 is none the removal could mean");

    var self = new ContractAnchor("Shop.Cart", null, []);
    MessageContractLock[] locks = [new("Shop.Cart", 1, "Shop.Cart", null, [], _shape)];
    MessageContractRemoval[] another = [new("Shop.Order", 1, "Orders moved")];
    string run(params IdentifiedContract[] types) => string.Join("; ",
      MessageContractCheck.Run(types, locks, requireReason: true, another).Select(static f => $"{f.Kind} {f.Message} {f.Version}: {f.Detail}"));

    await Assert.That(run()).IsEqualTo("VersionGone Shop.Cart 1: Shop.Cart").Because("the removal is of another message");
    await Assert.That(run(new IdentifiedContract("Shop.Cart", new DeclaredContract(self, null, self, 1, ["r"], _shape)))).IsEqualTo("");
  }

  private static string _run(int[] types, int locked, int removed) {
    var self = new ContractAnchor("Shop.Cart", null, []);
    return string.Join("; ", MessageContractCheck.Run(
      [.. types.Select(version => new IdentifiedContract("Shop.Cart", new DeclaredContract(self, null, self, version, ["r"], _shape)))],
      [.. Enumerable.Range(1, locked).Select(static version => new MessageContractLock("Shop.Cart", version, "Shop.Cart", null, [], _shape))],
      requireReason: true, [new("Shop.Cart", removed, _removal.Reason)]).Select(static f => $"{f.Kind} {f.Message} {f.Version}: {f.Detail}"));
  }

  private static KeyValuePair<string, string> _file(string name, string text) => KeyValuePair.Create("/p/.whizbang/contracts/Shop.Cart/" + name, text);
}
