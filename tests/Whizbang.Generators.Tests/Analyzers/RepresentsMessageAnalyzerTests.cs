// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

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
        [RepresentsMessage("Sales.CartCreated", Version = 2)] {{CART}}
        [RepresentsMessage("Sales.CartCreated", Version = 1)] public record OldCart : IEvent;
        [RepresentsMessage("Sales.CartCreated")] public record AnyCart : IEvent;
        [RepresentsMessage("Sales.Ship", Version = 1), RepresentsMessage("Sales.Ship", Version = 2)] public record Ship : ICommand;
        """))).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("""[RepresentsMessage(" ")] public record Cart : IEvent;""", "the name is blank")]
  [Arguments("""[RepresentsMessage("Sales.Cart", Version = -1)] public record Cart : IEvent;""", "from 1 up")]
  [Arguments("""[RepresentsMessage("Sales.Cart")] public record Cart;""", "not an event, a command or a message")]
  [Arguments("""[RepresentsMessage("Sales.Cart")] public abstract record Cart : IEvent;""", "abstract")]
  [Arguments("""[RepresentsMessage("Sales.Cart")] public record Cart<T> : IEvent;""", "generic")]
  [Arguments("""[RepresentsMessage("Sales.Cart"), SchemaVersion(1)] public record Cart : IEvent;""", "[SchemaVersion]")]
  [Arguments("""[RepresentsMessage("Sales.Cart"), PinnedId("aaaaaaaa-0000-0000-0000-000000000001")] public record Cart : IEvent;""", "[PinnedId]")]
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
        [RepresentsMessage("Sales.Cart"{{version}})] public record A : IEvent;
        [RepresentsMessage("Sales.Cart"{{version}})] public record B : IEvent;
        [RepresentsMessage("Sales.Cart", Version = 9)] public record C : IEvent;
        """);

    await Assert.That(_ids(found)).IsEqualTo("WHIZ231 WHIZ231");
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).IsEqualTo(
      $"'A' and 'B' both represent {named} of message 'Sales.Cart'. Keep one of them, or give them different versions.");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneTypeThatNamesAVersionTwice_IsAnErrorAsync() {
    await Assert.That(_ids(await _runAsync("""[RepresentsMessage("Sales.Cart", Version = 1), RepresentsMessage("Sales.Cart", Version = 1)] public record A : IEvent;""")))
      .IsEqualTo("WHIZ230");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageThatIsHere_IsAWarning_InThisProjectOrAReferencedOneAsync() {
    // The real type always wins, so the local one would never be read.
    var here = await _runAsync("""
        public record Cart : IEvent;
        [RepresentsMessage("TestApp.Cart")] public record Mine : IEvent;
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
        [RepresentsMessage("Sales.Cart")] public record Mine : IEvent;
        """)).AddReferences(sales.ToMetadataReference()).WithAssemblyName("Shipping");
    await Assert.That(_ids(await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>(shipping))).IsEqualTo("WHIZ232");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARepresentation_IsNoContractOfThisProjectAsync() {
    // It is another service's message, so it has no version to give and nothing to lock.
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(_source($$"""[RepresentsMessage("Sales.CartCreated", Version = 2)] {{CART}}""")))
      .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).Select(static d => d.Id).ToArray()).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARepresentation_NeedsNoPinnedIdAsync() {
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<PinnedIdAnalyzer>(_source($$"""[RepresentsMessage("Sales.CartCreated")] {{CART}}""")))
      .Where(static d => d.Id == "WHIZ110").ToArray()).IsEmpty();
    await Assert.That((await AnalyzerTestHelper.GetDiagnosticsAsync<PinnedIdAnalyzer>(_source(CART))).Count(static d => d.Id == "WHIZ110")).IsEqualTo(1);
  }

  [RequiresAssemblyFiles]
  private static async Task<Diagnostic[]> _runAsync(string types) => [..
    (await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>(_source(types)))
    .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).OrderBy(static d => d.Location.SourceSpan.Start)];

  private static string _ids(IEnumerable<Diagnostic> diagnostics) =>
    string.Join(" ", diagnostics.Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).Select(static d => d.Id));

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace TestApp;
      {{types}}
      """;
}
