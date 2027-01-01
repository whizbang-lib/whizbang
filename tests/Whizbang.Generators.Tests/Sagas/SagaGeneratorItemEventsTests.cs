// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generators;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// Decision 1 of the closing-the-books design (#2696): a saga's progress events stay Sourced while the run is open.
/// Recovery reads an item's terminal event exactly because the projection lost an update, and consumption-gated reaping
/// would delete that event at that very moment; an item stream also holds <c>ItemFailedEvent</c>, which must stay Sourced,
/// so ephemeral siblings beside it would be refused at write time (WHIZ133).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
/// <docs>fundamentals/sagas/closing-the-books#design-progress-stays-sourced</docs>
[Category("SourceGenerators")]
[Category("Sagas")]
public class SagaGeneratorItemEventsTests {
  private static readonly string[] _itemEvents = ["ItemStartedEvent", "ItemCompletedEvent", "ItemFailedEvent"];

  /// <summary>
  /// The generated <c>ItemStartedEvent</c>, <c>ItemCompletedEvent</c> and <c>ItemFailedEvent</c> carry no
  /// <c>[Ephemeral]</c> and do not implement <c>IEphemeralEvent</c>, read from the generated source's symbols, in a
  /// compilation where both names resolve (so an unresolved name cannot make the check pass).
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-progress-stays-sourced</docs>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ItemEvents_AreNotEphemeralAsync() {
    var source = SagaGeneratorAbandonAfterTests.ATTRIBUTES + """
      namespace MyApp.Sagas {
        [Whizbang.Sagas.Saga("Import", AbandonAfter = "1.00:00:00")]
        public partial class ImportSaga { }
      }
      """;
    var compilation = (CSharpCompilation)AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(source);
    _ = CSharpGeneratorDriver.Create(new SagaGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);

    var ephemeralInterface = generated.GetTypeByMetadataName("Whizbang.Core.IEphemeralEvent");
    var ephemeralAttribute = generated.GetTypeByMetadataName("Whizbang.Core.Attributes.EphemeralAttribute");
    await Assert.That(ephemeralInterface).IsNotNull().Because("the check below is only meaningful when IEphemeralEvent resolves");
    await Assert.That(ephemeralAttribute).IsNotNull().Because("the check below is only meaningful when [Ephemeral] resolves");

    foreach (var name in _itemEvents) {
      var itemEvent = generated.GetTypeByMetadataName($"MyApp.Sagas.ImportSaga+{name}");
      await Assert.That(itemEvent).IsNotNull().Because($"the generator emits {name}");
      await Assert.That(itemEvent!.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, ephemeralInterface))).IsFalse()
        .Because($"{name} is read back by recovery while the run is open, so it must not be reaped on consumption");
      await Assert.That(itemEvent.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, ephemeralAttribute))).IsFalse()
        .Because($"{name} must stay Sourced beside ItemFailedEvent on its stream");
    }
  }
}
