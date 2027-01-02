// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Utilities;

/// <summary>
/// Which types stand in for a base type in JSON, as a message's shape records them: the same answer the generated JSON
/// context gives, so a lock never names a variant the context would not write.
/// </summary>
/// <docs>extending/source-generators/polymorphic-serialization</docs>
/// <code-under-test>src/Whizbang.Generators/Utilities/PolymorphicBases.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class PolymorphicBasesTests {
  [Test]
  [RequiresAssemblyFiles]
  public async Task AClassThatCanBeCreated_HasTheMessagesDerivedFromIt_HoweverFarDownAsync() {
    var variants = _variantsOfShape("""
        public record Shape { public string? Color { get; init; } }
        public record Circle : Shape, IEvent { public int Radius { get; init; } }
        public record Ring : Circle { public int Hole { get; init; } }
        public record Label : IEvent { public string? Text { get; init; } }
        public record Sketch : Shape { }
        """);

    await Assert.That(variants).IsEquivalentTo(["Circle {TestApp.Circle}", "Ring {TestApp.Ring}"])
      .Because("a message that derives from it stands in for it; a message that doesn't, and a type that is no message, do not");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnAbstractClassThatDeclaresNoVariants_HasNoneAsync() {
    // The generated context leaves such a class out, so nothing is ever written in its place.
    var variants = _variantsOfShape("""
        public abstract record Shape { public string? Color { get; init; } }
        public record Circle : Shape, IEvent { public int Radius { get; init; } }
        """);

    await Assert.That(variants).IsNull();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ADeclaredBaseThatCanBeCreated_HasNoVariants_AndAnAbstractOneHasThoseItDeclaresAsync() {
    const string declared = """
        [JsonPolymorphic, JsonDerivedType(typeof(Circle), "round")]
        public record Shape { public string? Color { get; init; } }
        public record Circle : Shape, IEvent { public int Radius { get; init; } }
        """;

    await Assert.That(_variantsOfShape(declared)).IsNull().Because("only an abstract base's declared variants are registered");
    await Assert.That(_variantsOfShape(declared.Replace("public record Shape", "public abstract record Shape")))
      .IsEquivalentTo(["Circle {TestApp.Circle}"]);
  }

  /// <summary>The variants recorded for <c>Shape</c>, the type of a member of the event <c>Drawing</c>, or null when it has none.</summary>
  [RequiresAssemblyFiles]
  private static string[]? _variantsOfShape(string types) {
    var compilation = GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", $$"""
        #nullable enable
        using System;
        using System.Text.Json.Serialization;
        using Whizbang.Core;
        namespace TestApp;
        public record Drawing : IEvent { public Shape? Main { get; init; } }
        {{types}}
        """);
    var errors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException("The test's source does not compile: " + string.Join("; ", errors.Select(static e => e.ToString())));
    }
    var shape = MessageContractShapeReader.Read(compilation.GetTypeByMetadataName("TestApp.Drawing")!, "event", compilation);
    return shape.Types.Single(static t => t.Name == "TestApp.Shape").Variants?.Select(static v => $"{v.Value} {v.Type}").ToArray();
  }
}
