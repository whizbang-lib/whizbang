// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>A folder per message on every operating system: scenario row C13 of message contract locking.</summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractPaths.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractPathsTests {
  private static readonly Dictionary<string, string> _none = [];

  [Test]
  [Arguments("Shop.Events.CartCreated", "Shop.Events.CartCreated")]
  [Arguments("Shop.Events+CartCreated", "Shop.Events+CartCreated")]
  [Arguments("cart-created_2", "cart-created_2")]
  [Arguments("orders/placed", "orders%2Fplaced")]
  [Arguments("a:b*c?d\"e<f>g|h\\i", "a%3Ab%2Ac%3Fd%22e%3Cf%3Eg%7Ch%5Ci")]
  [Arguments("100%", "100%25")]
  [Arguments("two words", "two%20words")]
  [Arguments("naïve", "na%C3%AFve")]
  [Arguments("cart🛒", "cart%F0%9F%9B%92")]
  [Arguments("..", ".%2E")]
  [Arguments("ends.", "ends%2E")]
  [Arguments("con", "%63on")]
  [Arguments("NUL.Event", "%4EUL.Event")]
  [Arguments("Console.Event", "Console.Event")]
  public async Task AKey_IsAFolderNameEverywhereAsync(string message, string expected) {
    await Assert.That(MessageContractPaths.FolderFor(message, _none)).IsEqualTo(expected);
  }

  [Test]
  public async Task AMessageThatHasAFolder_KeepsItAsync() {
    await Assert.That(MessageContractPaths.FolderFor("Shop.Cart", new Dictionary<string, string> { ["Shop.Cart"] = "wherever" }))
      .IsEqualTo("wherever");
  }

  [Test]
  public async Task TwoKeysThatDifferOnlyByCase_GetTwoFoldersAsync() {
    var first = MessageContractPaths.FolderFor("Shop.Cart", _none);
    var second = MessageContractPaths.FolderFor("shop.cart", new Dictionary<string, string> { ["Shop.Cart"] = first });

    await Assert.That(second.ToUpperInvariant()).IsNotEqualTo(first.ToUpperInvariant());
    await Assert.That(second).StartsWith("shop.cart~");
    await Assert.That(MessageContractPaths.FolderFor("shop.cart", new Dictionary<string, string> { ["Shop.Cart"] = first })).IsEqualTo(second);
  }

  [Test]
  public async Task AVeryLongKey_IsCutShort_AndStillItsOwnAsync() {
    var one = MessageContractPaths.FolderFor(new string('x', 300) + "1", _none);
    var two = MessageContractPaths.FolderFor(new string('x', 300) + "2", _none);

    await Assert.That(one.Length).IsLessThanOrEqualTo(120);
    await Assert.That(two).IsNotEqualTo(one);
  }

  [Test]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/v1.json", true)]
  [Arguments("C:\\repo\\.whizbang\\contracts\\Shop.Cart\\v12.json", true)]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/v1.json.orig", false)]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/v0.json", false)]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/vNext.json", false)]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/v1.5.json", false)]
  [Arguments("/repo/.whizbang/contracts/Shop.Cart/v-1.json", false)]
  [Arguments("/repo/.whizbang/contracts/v1.json", false)]
  [Arguments("/repo/contracts/Shop.Cart/v1.json", false)]
  [Arguments("/repo/.whizbang/pinned-type-ledger.json", false)]
  public async Task OnlyALockFile_IsReadAsOneAsync(string path, bool expected) {
    await Assert.That(MessageContractPaths.IsLockPath(path)).IsEqualTo(expected);
  }

  /// <summary>A package keeps its locks in a folder without the dot, because NuGet leaves dotted ones out. They are never a project's own.</summary>
  [Test]
  [Arguments("/home/me/.nuget/packages/sales/1.0.0/whizbang/contracts/Shop.Cart/v1.json", null, true)]
  [Arguments("/app/packages/sales/1.0.0/whizbang/contracts/Shop.Cart/v1.json", "/app/", true)]
  [Arguments("/app/whizbang/contracts/Shop.Cart/notes.json", "/app/", false)]
  public async Task ALockInAPackage_IsASenders_AndNeverTheProjectsOwnAsync(string path, string? project, bool isSenders) {
    await Assert.That(MessageContractPaths.IsSendersLockPath(path, project)).IsEqualTo(isSenders);
    await Assert.That(MessageContractPaths.IsOwnLockPath(path, project)).IsFalse();
  }
}
