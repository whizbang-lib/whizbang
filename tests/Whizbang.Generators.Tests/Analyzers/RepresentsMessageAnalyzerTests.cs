// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>#3373: a local type that stands for another service's message, checked when it is compiled.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Generators/Analyzers/RepresentsMessageAnalyzer.cs</code-under-test>
[Category("Analyzers")]
[Category("MessageContracts")]
public class RepresentsMessageAnalyzerTests {
  private const string CART = "public record CartForShipping : IEvent { public Guid CartId { get; init; } }";

  [Test]
  [RequiresAssemblyFiles]
  public async Task ATypeForAMessageItsProjectDoesNotHave_IsFineAsync() {
    await Assert.That(_ids(await _runAsync($$"""
        [RepresentsMessage("Sales.CartCreated, Sales", Version = 2)] {{CART}}
        [RepresentsMessage("Sales.CartCreated, Sales", Version = 1)] public record OldCart : IEvent;
        [RepresentsMessage("Sales.CartCreated, Sales")] public record AnyCart : IEvent;
        [RepresentsMessage("Sales.Ship, Sales", Version = 1), RepresentsMessage("Sales.Ship, Sales", Version = 2)] public record Ship : ICommand;
        """))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("""[RepresentsMessage(" ")] public record Cart : IEvent;""", "the name is blank")]
  [Arguments("""[RepresentsMessage("Sales.Cart")] public record Cart : IEvent;""", "'Sales.Cart' has no assembly")]
  [Arguments("""[RepresentsMessage("Sales.Cart, ")] public record Cart : IEvent;""", "has no assembly")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales", Version = -1)] public record Cart : IEvent;""", "from 1 up")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales")] public record Cart;""", "not an event, a command or a message")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales")] public abstract record Cart : IEvent;""", "abstract")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales")] public record Cart<T> : IEvent;""", "generic")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales")] internal record Cart : IEvent;""", "not public")]
  [Arguments("""internal static class Mine { [RepresentsMessage("Sales.Cart, Sales")] public record Cart : IEvent; }""", "not public")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales"), SchemaVersion(1)] public record Cart : IEvent;""", "[SchemaVersion]")]
  [Arguments("""[RepresentsMessage("Sales.Cart, Sales"), PinnedId("aaaaaaaa-0000-0000-0000-000000000001")] public record Cart : IEvent;""", "[PinnedId]")]
  public async Task WhereItCannotWork_IsAnErrorThatSaysWhyAsync(string type, string because) {
    var found = await _runAsync(type);

    await Assert.That(_ids(found)).IsEqualTo("WHIZ230");
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains(because);
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments(", Version = 2", "version 2")]
  [Arguments("", "any version")]
  public async Task TwoTypesForOneMessageAndVersion_IsAnErrorOnBothAsync(string version, string named) {
    var found = await _runAsync($$"""
        [RepresentsMessage("Sales.Cart, Sales"{{version}})] public record A : IEvent;
        [RepresentsMessage("Sales.Cart, Sales"{{version}})] public record B : IEvent;
        [RepresentsMessage("Sales.Cart, Sales", Version = 9)] public record C : IEvent;
        """);

    await Assert.That(_ids(found)).IsEqualTo("WHIZ231 WHIZ231");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).IsEqualTo(
      $"'A' and 'B' both represent {named} of message 'Sales.Cart'. Keep one of them, or give them different versions.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageSentFromTwoAssemblies_CanBeNamedUnderBoth_AndIsStillOneMessageAsync() {
    // Its sender moved it to another assembly, and both names are out there.
    await Assert.That(_ids(await _runAsync("""
        [RepresentsMessage("Sales.Cart, Sales"), RepresentsMessage("Sales.Cart, Sales.Contracts")] public record A : IEvent;
        """))).IsEqualTo("");
    await Assert.That(_ids(await _runAsync("""
        [RepresentsMessage("Sales.Cart, Sales")] public record A : IEvent;
        [RepresentsMessage("Sales.Cart, Sales.Contracts")] public record B : IEvent;
        """))).IsEqualTo("WHIZ231 WHIZ231").Because("a message is read by its full name, whichever assembly sent it");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageWithANameOfItsOwn_IsFoundInItsLocksByTheTypeItIsSentAsAsync() {
    // The type was renamed for version 2; its locks are kept under the message's own name.
    static (string, string?) locked(int version, string type, string id) => ($"/repo/.whizbang/represented/cart/v{version}.json",
      new MessageContractLock("cart", version, type, null, [], new("event", [new(id, "guid", Required: true)], [])).ToJson());
    var named = locked(1, "Sales.OldCart", "Id");
    var renamed = locked(2, "Sales.Cart", "CartId");
    const string reader = "public record Mine : IEvent { public required Guid CartId { get; init; } }";

    await Assert.That(_ids(await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\", Version = 2)] {reader}", named, renamed))).IsEqualTo("");
    await Assert.That(_ids(await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\", Version = 1)] {reader}", named, renamed))).IsEqualTo("WHIZ233");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneTypeThatNamesAVersionTwice_IsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync("""[RepresentsMessage("Sales.Cart, Sales", Version = 1), RepresentsMessage("Sales.Cart, Sales", Version = 1)] public record A : IEvent;""")))
      .IsEqualTo("WHIZ230");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageThatIsHere_IsAWarning_InThisProjectOrAReferencedOneAsync() {
    // The real type always wins, so the local one would never be read.
    var here = await _runAsync("""
        public record Cart : IEvent;
        [RepresentsMessage("TestApp.Cart, TestApp")] public record Mine : IEvent;
        """);
    await Assert.That(_ids(here)).IsEqualTo("WHIZ232");
    await Assert.That(here[0].Severity).IsEqualTo(DiagnosticSeverity.Warning);

    var sales = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences("""
        using Whizbang.Core;
        namespace Sales;
        public record Cart : IEvent;
        [Whizbang.Core.Attributes.SchemaVersion("order", 1)] public record Order : IEvent;
        """);
    var shipping = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(_source("""
        [RepresentsMessage("Sales.Cart, Sales")] public record Mine : IEvent;
        """)).AddReferences(sales.ToMetadataReference()).WithAssemblyName("Shipping");
    await Assert.That(_ids(await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>(shipping))).IsEqualTo("WHIZ232");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARepresentation_IsNoContractOfThisProjectAsync() {
    // It is another service's message, so it has no version to give and nothing to lock.
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(_source($$"""[RepresentsMessage("Sales.CartCreated, Sales", Version = 2)] {{CART}}""")))
      .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).Select(static d => d.Id).ToArray()).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARepresentation_CanSayWhichNamesItsMembersHadAsync() {
    // The versions are the sender's, and one type reads the message from before and after its sender renamed a member.
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(_source("""
        [RepresentsMessage("Sales.Cart, Sales")]
        public record Mine : IEvent { [InVersions(Through = 1, Name = "Customer", Reason = "Theirs")] public required string Buyer { get; init; } }
        """))).Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).Select(static d => d.Id).ToArray()).IsEmpty();
    await Assert.That(_ids(await _runAsync("""
        [RepresentsMessage("Sales.Cart, Sales")]
        public class Mine(string buyer) : IEvent { [InVersions(Through = 1, Name = "Customer", Reason = "Theirs")] public string Buyer { get; } = buyer; }
        """))).IsEqualTo("WHIZ234").Because("its value under the former name would be lost");
    await Assert.That(_ids(await _runAsync("""
        [RepresentsMessage("Sales.Cart, Sales")]
        public record Mine : IEvent {
          [InVersions(Through = 1, Name = "Total", Reason = "Theirs")] public decimal Net { get; init; }
          public decimal Total { get; init; }
        }
        """))).IsEqualTo("WHIZ228").Because("nothing tells whose an old value is, whichever service sent it");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheSendersLock_SaysWhetherTheTypeCanReadItAsync() {
    const string reader = "public record CartForShipping : IEvent { public required Guid CartId { get; init; } public string? Coupon { get; init; } }";
    var first = _senders(1, [new("Id", "guid", Required: true)]);
    var second = _senders(2, [new("CartId", "guid", Required: true), new("Total", "decimal")]);

    await Assert.That(_ids(await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\", Version = 2)] {reader}", first, second))).IsEqualTo("");
    var found = await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\", Version = 1)] {reader}", first, second);
    await Assert.That(_ids(found)).IsEqualTo("WHIZ233");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture))
      .IsEqualTo("'CartForShipping' can't read message 'Sales.Cart': version 1: it requires 'CartId', which the message doesn't have");

    // With no version named, the latest is the one that matters.
    await Assert.That(_ids(await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\")] {reader}", first, second))).IsEqualTo("");
    await Assert.That(_ids(await _runAsync($"[RepresentsMessage(\"Sales.Other, Sales\")] {reader}", first))).IsEqualTo("").Because("nothing is known about that message");
    await Assert.That((await _runAsync($"[RepresentsMessage(\"Sales.Cart, Sales\", Version = 3)] {reader}", first, second))[0].GetMessage(CultureInfo.InvariantCulture))
      .Contains("version 3 is not among the locks at hand, which go up to 2");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ALockFromAnotherProjectsFolder_IsTheSenders_AndNotThisProjectsAsync() {
    // The sender lives in the same repository, so the project names its folder instead of keeping a copy.
    var file = ("/repo/Sales/.whizbang/contracts/Sales.Cart/v1.json", _senders(1, [new("Id", "guid", Required: true)]).Item2);
    var source = _source("[RepresentsMessage(\"Sales.Cart, Sales\")] public record Mine : IEvent { public required Guid CartId { get; init; } }\npublic record Own : IEvent;");
    Dictionary<string, string> options = new() { ["build_property.ProjectDir"] = "/repo/Shipping/" };

    await Assert.That(_ids(await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>(source, [file], options))).IsEqualTo("WHIZ233");
    // WHIZ212: this project's own message has never been locked. The sender's lock is neither one of its own, nor an event gone missing.
    await Assert.That(_ids(await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(source, [file], options))).IsEqualTo("WHIZ212");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASendersLockThatCannotBeRead_IsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync("[RepresentsMessage(\"Sales.Cart, Sales\")] public record Mine : IEvent;", ("/repo/.whizbang/represented/Sales.Cart/v1.json", "{"))))
      .IsEqualTo("WHIZ215");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASendersLockWithoutText_IsAnEmptyOne_AndAnErrorAsync() {
    const string path = "/repo/.whizbang/represented/Sales.Cart/v1.json";
    var found = await _runAsync("[RepresentsMessage(\"Sales.Cart, Sales\")] public record Mine : IEvent;", (path, null));

    await Assert.That(_ids(found)).IsEqualTo("WHIZ215");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains(path).And.Contains("it is empty. Restore it from Git.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARepresentation_NeedsNoPinnedIdAsync() {
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<PinnedIdAnalyzer>(_source($$"""[RepresentsMessage("Sales.CartCreated, Sales")] {{CART}}""")))
      .Where(static d => d.Id == "WHIZ110").ToArray()).IsEmpty();
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<PinnedIdAnalyzer>(_source(CART))).Count(static d => d.Id == "WHIZ110")).IsEqualTo(1);
  }

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _runAsync(string types, params (string, string?)[] files) => [..
    (await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>(_source(types), files))
    .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).OrderBy(static d => d.Location.SourceSpan.Start)];

  private static string _ids(IEnumerable<Diagnostic> diagnostics) =>
    string.Join(" ", diagnostics.Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).Select(static d => d.Id));

  private static (string, string?) _senders(int version, ContractField[] fields) => ($"/repo/.whizbang/represented/Sales.Cart/v{version}.json",
    new MessageContractLock("Sales.Cart", version, "Sales.Cart", null, [], new("event", fields, [])).ToJson());

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace TestApp;
      {{types}}
      """;
}
