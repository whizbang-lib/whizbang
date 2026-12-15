// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The decision (#2275): a foreign delete marks or clears the rows it targets through setters, and a fan-out never purges
/// them. A purge is the one action that would make the replay order hard (a purged row has no own event to fold the
/// foreign events after), and an order outlives its customer. The contract holds it: a fan-out's <c>Apply</c> returns a
/// collective spec, whose setters only assign, so no fan-out can express a removal.
/// </summary>
/// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-no-purge</docs>
/// <tests>src/Whizbang.Core/Perspectives/IPerspectiveFanOutFor.cs</tests>
/// <tests>src/Whizbang.Core/Perspectives/ICollectiveSetters.cs</tests>
[Category("Analyzers")]
[Category("FanOut")]
public class PerspectiveFanOutNoPurgeTests {
  private const string SOURCE = """
      #nullable enable
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public sealed class OrderSummary {
        [PhysicalField] [Indexed] public Guid CustomerId { get; init; }
      }

      public sealed record CustomerDeleted : IEvent;

      public class OrderSummaryProjection : IPerspectiveFanOutFor<OrderSummary, CustomerDeleted> {
        public static FanOutKey<OrderSummary> Targets => FanOut.By<OrderSummary>(o => o.CustomerId);

        public ApplyResult<OrderSummary> Apply(CustomerDeleted e) => ApplyResult<OrderSummary>.Purge();
      }
      """;

  /// <summary>
  /// A fan-out <c>Apply</c> that returns a purge, the shape a row's own <c>Apply</c> purges with, does not implement the
  /// contract, so it does not compile.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-no-purge</docs>
  [Test]
  public async Task NoPurge_AFanOutApplyThatReturnsAPurge_DoesNotCompileAsync() {
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(SOURCE);

    var errors = compilation.GetDiagnostics()
      .Where(static d => d.Severity == DiagnosticSeverity.Error)
      .Select(static d => d.Id)
      .ToList();

    await Assert.That(errors).IsEquivalentTo(["CS0738"])
      .Because("the fan-out's Apply must return a collective spec, which cannot purge");
  }

  /// <summary>
  /// Every member of the setters a fan-out spec is written with assigns a value and returns the setters: none removes a
  /// row. A member added to them that is not one of these is a new action a fan-out could take, and reopens the decision.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-no-purge</docs>
  [Test]
  public async Task NoPurge_TheSettersAFanOutSpecIsWrittenWith_OnlyAssignAsync() {
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(SOURCE);
    var setters = compilation.GetTypeByMetadataName("Whizbang.Core.Perspectives.ICollectiveSetters`1");
    var spec = compilation.GetTypeByMetadataName("Whizbang.Core.Perspectives.ICollectiveSpec`1");

    await Assert.That(setters).IsNotNull();
    await Assert.That(spec).IsNotNull();
    var members = setters!.GetMembers().ToList();
    await Assert.That(members.Select(static m => m.Name).Distinct().Order(StringComparer.Ordinal).ToList())
      .IsEquivalentTo(["SetProperty", "UpsertElement"])
      .Because("a fan-out changes the rows it targets by assigning them, and only so");
    await Assert.That(members.All(m => m is IMethodSymbol method
        && SymbolEqualityComparer.Default.Equals(method.ReturnType.OriginalDefinition, setters))).IsTrue()
      .Because("each setter returns the setters, to chain the next assignment, and nothing that ends the row");
    await Assert.That(spec!.GetMembers().OfType<IPropertySymbol>().Select(static p => p.Name).Order(StringComparer.Ordinal).ToList())
      .IsEquivalentTo([
        "Options", "Setters", "Where", "Whizbang.Core.Perspectives.ICollectiveSpecSetters.UntypedOptions",
        "Whizbang.Core.Perspectives.ICollectiveSpecSetters.UntypedSetters", "Whizbang.Core.Perspectives.ICollectiveSpecSetters.UntypedWhere"])
      .Because("the spec carries its setters, the rows they apply to, and the options of its apply (#3028 addendum A.2)");
    await Assert.That(spec.GetMembers().OfType<IMethodSymbol>().All(static m => m.MethodKind == MethodKind.PropertyGet)).IsTrue()
      .Because("and no action of its own");
  }
}
