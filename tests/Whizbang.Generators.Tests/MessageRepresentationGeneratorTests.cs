// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>#3373: each type that stands for another service's message registers itself when its assembly loads.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Generators/MessageRepresentationGenerator.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageRepresentationGeneratorTests {
  [Test]
  [RequiresAssemblyFiles]
  public async Task EachRepresentation_IsRegisteredWithItsRequiredMembersAsync() {
    var (generated, errors) = _run("""
        [RepresentsMessage("Sales.Cart, Sales", Version = 2), RepresentsMessage("Sales.Cart, Sales", Version = 1)]
        public record CartForShipping : IEvent {
          public required Guid CartId { get; init; }
          [JsonPropertyName("who")] public required string Customer { get; init; }
          public required string? Note { get; init; }
          public decimal Total { get; init; }
          [Protected("personal")] public string? Email { get; init; }
        }
        [RepresentsMessage("Sales.\"Ship\", Sales, Version=1.0.0.0")] public record Ship : ICommand;
        """);

    await Assert.That(errors).IsEqualTo("");
    await Assert.That(generated).Contains("""new("Sales.Cart, Sales", 1, typeof(global::TestApp.CartForShipping), ["CartId", "who"], ["CartId", "Note", "Total", "who"])""");
    await Assert.That(generated).Contains("""new("Sales.Cart, Sales", 2, typeof(global::TestApp.CartForShipping), ["CartId", "who"], ["CartId", "Note", "Total", "who"])""");
    await Assert.That(generated).Contains("""new("Sales.\"Ship\", Sales", 0, typeof(global::TestApp.Ship), [], [])""");
    await Assert.That(generated).Contains("ModuleInitializer");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task WithoutAny_NothingIsGeneratedAsync() {
    await Assert.That(_run("public record Cart : IEvent;").Generated).IsEqualTo("");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneThatCannotBeRead_IsLeftOutAsync() {
    await Assert.That(_run("""
        [RepresentsMessage("Sales.Cart, Sales")] public abstract record A : IEvent;
        [RepresentsMessage("Sales.Cart, Sales")] public record B<T> : IEvent;
        [RepresentsMessage("Sales.Cart, Sales")] public record C;
        [RepresentsMessage(" ")] public record D : IEvent;
        [RepresentsMessage("Sales.Cart, Sales")] internal record E : IEvent;
        """).Generated).IsEqualTo("");
  }

  [RequiresAssemblyFiles]
  private static (string Generated, string Errors) _run(string types) {
    var (result, output) = GeneratorTestHelper.RunGeneratorWithFullReferences(new MessageRepresentationGenerator(), $$"""
        #nullable enable
        using System;
        using System.Text.Json.Serialization;
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace TestApp;
        {{types}}
        """);
    return (string.Join("\n", result.GeneratedTrees.Select(static t => t.ToString())),
      string.Join("; ", output.GetDiagnostics().Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Select(static d => d.ToString())));
  }
}
