// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>A project's lock files read together: what is a lock, and what is wrong across files.</summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractLockSet.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractLockSetTests {
  [Test]
  public async Task OnlyLockFilesAreRead_AndEachIsAsync() {
    var set = _read(("/p/.whizbang/contracts/cart/v1.json", _json("cart", 1)), ("/p/.whizbang/contracts/cart/v2.json", _json("cart", 2)),
      ("/p/.whizbang/pinned-type-ledger.json", "{}"), ("/p/appsettings.json", "not json"));

    await Assert.That(set.Locks.Select(static l => $"{l.Message} {l.Version}").ToArray()).IsEquivalentTo(["cart 1", "cart 2"]);
    await Assert.That(set.Unusable.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AFileThatCannotBeUsed_IsNamedWithItsProblemAsync() {
    var set = _read(("/p/.whizbang/contracts/cart/v1.json", ""), ("/p/.whizbang/contracts/cart/v2.json", _json("cart", 3)));

    await Assert.That(set.Locks.Count).IsEqualTo(0);
    await Assert.That(set.Unusable.ToArray()).IsEquivalentTo(new UnusableLock[] {
      new("/p/.whizbang/contracts/cart/v1.json", ContractLockProblem.Empty),
      new("/p/.whizbang/contracts/cart/v2.json", ContractLockProblem.Misplaced),
    });
  }

  [Test]
  public async Task OneVersionInTwoFolders_IsAProblemAsync() {
    // A merge can bring in the same message under two folder names.
    var set = _read(("/p/.whizbang/contracts/cart/v1.json", _json("cart", 1)), ("/p/.whizbang/contracts/cart~ab/v1.json", _json("cart", 1)));

    await Assert.That(set.Unusable.ToArray()).IsEquivalentTo(new UnusableLock[] { new("/p/.whizbang/contracts/cart~ab/v1.json", ContractLockProblem.Duplicate) });
  }

  private static MessageContractLockSet _read(params (string Path, string Text)[] files) =>
    MessageContractLockSet.Read(files.Select(static f => KeyValuePair.Create(f.Path, f.Text)));

  private static string _json(string message, int version) =>
    new MessageContractLock(message, version, "Shop.Cart", null, [], new("event", [], [])).ToJson();
}
