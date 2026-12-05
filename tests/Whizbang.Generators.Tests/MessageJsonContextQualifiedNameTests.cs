// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2843: the generated JSON context is written into <c>&lt;Assembly&gt;.Generated</c>, inside the assembly's own
/// namespace, so a type the assembly declares there under a framework type's simple name (<c>MessageEnvelope&lt;T&gt;</c>,
/// <c>MessageHop</c>, <c>MessageId</c>) wins over the generated file's <c>using</c> directives and captures every
/// unqualified reference to the framework type: the build fails. Every framework type the generated context names
/// must be written fully qualified. One test checks that mechanically over the whole output of a message set that
/// exercises every generated shape; the other compiles that set beside look-alike types and round-trips it.
/// </summary>
[Category("SourceGenerators")]
[Category("JsonSerialization")]
public class MessageJsonContextQualifiedNameTests {

  /// <summary>
  /// Messages that reach every kind of metadata the context generates: a positional event and a command with init-only
  /// and settable members, nested records, List, IReadOnlyList, array and Dictionary members, an enum and a nullable
  /// enum, a polymorphic abstract member, a strong id and the framework's own MessageId as members, and a composite.
  /// Framework types are named fully qualified, as a consumer beside look-alikes must name them.
  /// </summary>
  private const string MESSAGES = """
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    public enum Shade { Light, Dark }

    public sealed record Line(string Sku, int Quantity);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
    [JsonDerivedType(typeof(CardPayment), "card")]
    [JsonDerivedType(typeof(CashPayment), "cash")]
    public abstract record Payment {
      public decimal Amount { get; init; }
    }

    public sealed record CardPayment : Payment {
      public string Last4 { get; init; } = "";
    }

    public sealed record CashPayment : Payment;

    [global::Whizbang.Core.WhizbangId]
    public readonly partial struct OrderId;

    public sealed record OrderPlaced(
        OrderId Order,
        global::Whizbang.Core.ValueObjects.MessageId Source,
        List<Line> Lines,
        IReadOnlyList<string> Tags,
        int[] Codes,
        Dictionary<string, int> Counts,
        Shade Shade,
        Shade? Accent,
        Payment Payment) : global::Whizbang.Core.IEvent;

    public sealed class ShipOrder : global::Whizbang.Core.ICommand {
      public Guid OrderId { get; init; }
      public string? Note { get; set; }
    }

    public sealed class OrderBatch : global::Whizbang.Core.Minting.CompositeEventBase;
    """;

  /// <summary>Types under the framework's own simple names, declared where they enclose the generated namespace.</summary>
  private const string LOOK_ALIKES = """
    public class MessageEnvelope<TMessage> { }
    public class MessageHop { }
    public readonly struct MessageId { }
    public readonly struct CorrelationId { }
    public class MessageDispatchContext { }
    public static class JsonContextRegistry { }
    public interface IMessage { }
    public interface IEvent { }
    public interface ICommand { }
    """;

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_EveryFrameworkTypeTheContextNames_IsWrittenFullyQualifiedAsync() {
    const string assemblyName = "QualifiedNameProbe";
    var (_, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()],
      $"namespace {assemblyName};\n{MESSAGES}", assemblyName);

    var unqualified = new List<string>();
    foreach (var tree in output.SyntaxTrees.Where(static t => t.FilePath.Contains(nameof(MessageJsonContextGenerator), StringComparison.Ordinal))) {
      var model = output.GetSemanticModel(tree);
      foreach (var name in (await tree.GetRootAsync()).DescendantNodes().OfType<SimpleNameSyntax>()) {
        // `var` names no type in the source: the type it infers is written where the value comes from.
        if (_isQualified(name) || name is IdentifierNameSyntax { IsVar: true }
            || name.Ancestors().OfType<UsingDirectiveSyntax>().Any()) {
          continue;
        }
        if (model.GetSymbolInfo(name).Symbol is INamedTypeSymbol type && _isFrameworkType(type, output.Assembly)) {
          var line = tree.GetLineSpan(name.Span).StartLinePosition.Line + 1;
          unqualified.Add($"{Path.GetFileName(tree.FilePath)}({line}): {name}");
        }
      }
    }

    await Assert.That(unqualified).IsEmpty()
      .Because("a type the consumer declares under the same simple name captures an unqualified reference; found: "
             + string.Join(", ", unqualified.Distinct().Take(40)));
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_MessagesBesideLookAlikeFrameworkTypes_CompileAndRoundTripUnchangedAsync() {
    var plain = _roundTrip(withLookAlikes: false);
    var beside = _roundTrip(withLookAlikes: true);

    await Assert.That(beside).IsEquivalentTo(plain)
      .Because("look-alike types in the consumer's namespace must change nothing the generated context writes");
    await Assert.That(beside[0]).Contains("\"p\":{")
      .Because("the envelope of the event round-trips with its payload");
  }

  /// <summary>
  /// Whether the name is the last part of a qualified name or member access (its qualifier then decides what it
  /// binds to), or the alias-qualified part of <c>global::X</c>.
  /// </summary>
  private static bool _isQualified(SimpleNameSyntax name) => name.Parent switch {
    QualifiedNameSyntax qualified => qualified.Right == name,
    AliasQualifiedNameSyntax alias => alias.Name == name,
    MemberAccessExpressionSyntax access => access.Name == name,
    _ => false,
  };

  /// <summary>A type from a Whizbang framework assembly, not one the compilation itself declares.</summary>
  private static bool _isFrameworkType(INamedTypeSymbol type, IAssemblySymbol self) =>
    !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, self)
    && type.ContainingAssembly?.Name.StartsWith("Whizbang", StringComparison.Ordinal) == true;

  /// <summary>
  /// Compiles the message set (beside the look-alikes, or not) with a probe that writes an envelope of the event and
  /// of the command through the generated context, reads each back and writes it again; returns what it wrote.
  /// </summary>
  [RequiresAssemblyFiles()]
  private static string[] _roundTrip(bool withLookAlikes) {
    var assemblyName = "LookAlikeProbe" + Guid.CreateVersion7().ToString("N");
    var source = $$"""
      namespace {{assemblyName}};
      {{MESSAGES}}
      {{(withLookAlikes ? LOOK_ALIKES : "")}}

      public static class EnvelopeProbe {
        private static readonly global::System.Guid _id = global::System.Guid.Parse("01938a4e-0000-7000-8000-000000000001");
        private static readonly global::System.Text.Json.JsonSerializerOptions _options =
          global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

        public static string[] All() {
          _ = global::{{assemblyName}}.Generated.MessageJsonContext.Default;
          var payment = new CardPayment { Amount = 12.5m, Last4 = "4242" };
          var placed = new OrderPlaced(
            OrderId.From(_id), global::Whizbang.Core.ValueObjects.MessageId.From(_id),
            [new Line("sku-1", 2)], ["a", "b"], [1, 2], new() { ["x"] = 1 }, Shade.Dark, Shade.Light, payment);
          return [RoundTrip(placed), RoundTrip(new ShipOrder { OrderId = _id, Note = "fragile" })];
        }

        private static string RoundTrip<T>(T payload) {
          var envelope = new global::Whizbang.Core.Observability.MessageEnvelope<T>(
            global::Whizbang.Core.ValueObjects.MessageId.From(_id), payload, []) { SourceStreamVersion = 3 };
          var info = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::Whizbang.Core.Observability.MessageEnvelope<T>>)
            _options.GetTypeInfo(typeof(global::Whizbang.Core.Observability.MessageEnvelope<T>));
          var json = global::System.Text.Json.JsonSerializer.Serialize(envelope, info);
          var again = global::System.Text.Json.JsonSerializer.Serialize(global::System.Text.Json.JsonSerializer.Deserialize(json, info)!, info);
          if (json != again) {
            throw new global::System.InvalidOperationException($"{typeof(T).Name} did not round-trip: {json} became {again}");
          }
          return json;
        }
      }
      """;
    var (_, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()], source, assemblyName);
    using var image = new MemoryStream();
    var emitted = output.Emit(image);
    if (!emitted.Success) {
      throw new InvalidOperationException((withLookAlikes ? "Beside look-alikes, the" : "The") + " message set does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Take(20)));
    }
    var assembly = System.Reflection.Assembly.Load(image.ToArray());
    var probe = assembly.GetType($"{assemblyName}.EnvelopeProbe", throwOnError: true)!;
    return (string[])probe.GetMethod("All")!.Invoke(null, null)!;
  }
}
