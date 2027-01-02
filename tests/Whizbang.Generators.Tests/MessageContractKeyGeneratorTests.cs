// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A message renamed in one assembly and versioned from another: <c>[SchemaVersion(typeof(Basket), 2)]</c> has to reach the
/// message Basket was first locked as (scenario rows D1 and D3 of message contract locking).
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/MessageContractKeyGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Contracts/DeclaredContractReader.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractKeyGeneratorTests {
  private const string PIN = "aaaaaaaa-0000-0000-0000-000000000001";
  private const string LEDGER_PATH = "/repo/.whizbang/pinned-type-ledger.json";
  private static readonly (string, string?) _cartLock = ("/repo/.whizbang/contracts/Shop.Cart/v1.json", _lock("Shop.Cart", 1, "Shop.Cart", PIN));

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARenamedMessage_CarriesItsKeyAsync() {
    await Assert.That(_generated(_ledger("Shop.Basket", "Shop.Cart"), _cartLock))
      .Contains("""[assembly: global::System.Reflection.AssemblyMetadata("Whizbang.MessageContract", "Shop.Basket=Shop.Cart")]""");
    // The message carries it too, so a service that only knows the former name still recognizes it.
    await Assert.That(_generatedFor("namespace Shop; public record Basket;", _ledger("Shop.Basket", "Shop.Cart"), _cartLock))
      .Contains("""MessageContracts.Registered.RegisterKey(typeof(global::Shop.Basket), "Shop.Cart");""");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public class Nothing;")]
  [Arguments("namespace Shop; public class Outer { private record Basket; }")]
  public async Task ATypeThatIsGone_IsNeverNamedInCodeAsync(string source) {
    // The ledger still has it after its class was deleted, and naming it would break the build.
    await Assert.That(_generatedFor(source, _ledger("Shop.Basket", "Shop.Cart"), _cartLock)).DoesNotContain("typeof");
    await Assert.That(_generatedFor(source, _ledger("Shop.Outer+Basket", "Shop.Cart"), _cartLock)).DoesNotContain("typeof").Because("a private type can't be named either");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageNamedAfterItsType_AndAProjectWithoutLocks_CarryNothingAsync() {
    await Assert.That(_generated(_ledger("Shop.Cart", "Shop.Trolley"), _cartLock)).IsEqualTo("");
    await Assert.That(_generated(_ledger("Shop.Basket", "Shop.Cart"))).IsEqualTo("");
    await Assert.That(_generated(_cartLock)).IsEqualTo("");
    await Assert.That(_generated(_ledger("Shop.Basket", "Shop.Cart"), ("/repo/.whizbang/contracts/Shop.Cart/v1.json", "<<<<<<< HEAD"))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AFileTheBuildCanNotRead_IsPassedOver_AndTheOthersStillCountAsync() {
    const string key = """[assembly: global::System.Reflection.AssemblyMetadata("Whizbang.MessageContract", "Shop.Basket=Shop.Cart")]""";
    (string, string?) unreadLedger = ("/repo/Other/.whizbang/pinned-type-ledger.json", null);
    (string, string?) unreadLock = ("/repo/.whizbang/contracts/Shop.Pay/v1.json", null);

    await Assert.That(_generated(unreadLedger, _cartLock)).IsEqualTo("").Because("nothing says which type the lock's message is now");
    await Assert.That(_generated(_ledger("Shop.Basket", "Shop.Cart"), unreadLock)).IsEqualTo("").Because("a lock without text names no message");
    await Assert.That(_generated(unreadLedger, _ledger("Shop.Basket", "Shop.Cart"), unreadLock, _cartLock)).Contains(key);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionInAnotherProject_IsAVersionOfTheMessageItWasLockedAsAsync() {
    var contracts = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageContractKeyGenerator()],
      $$"""
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace Shop;
      [PinnedId("{{PIN}}")] public record Basket : IEvent;
      """, "Shop.Contracts", additionalFiles: [_ledger("Shop.Basket", "Shop.Cart"), _cartLock]).Output;
    var orders = GeneratorTestHelper.CreateCompilationWithFullReferences("Orders", """
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace Orders;
        [SchemaVersion(typeof(Shop.Basket), 2, Reason = "Several buyers")] public record BasketV2 : IEvent;
        """).AddReferences(contracts.ToMetadataReference());

    var found = await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(orders, null, new() { ["build_property.WhizbangLockContracts"] = "new" });

    await Assert.That(found.Single(static d => d.Id == "WHIZ223").GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .IsEqualTo("Version 2 of message 'Shop.Cart' is ready to lock");
  }

  [RequiresAssemblyFiles]
  private static string _generated(params (string, string?)[] files) => _generatedFor("public class Nothing;", files);

  [RequiresAssemblyFiles]
  private static string _generatedFor(string source, params (string, string?)[] files) =>
    string.Join("\n", GeneratorTestHelper.RunGenerator<MessageContractKeyGenerator>(source, files)
      .GeneratedTrees.Select(static t => t.ToString()));

  private static (string, string?) _ledger(string name, string formerName) => (LEDGER_PATH,
    $$"""{ "version": 1, "types": [ { "pinnedId": "{{PIN}}", "clrTypeName": "{{name}}", "kind": "event", "formerNames": ["{{formerName}}"] } ] }""");

  private static string _lock(string message, int version, string type, string pin) =>
    new MessageContractLock(message, version, type, pin, [], new("event", [], [])).ToJson();
}
