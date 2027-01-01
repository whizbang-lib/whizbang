// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Every generated runner registers its model's row form in <c>PerspectiveRowForms</c> from a <c>[ModuleInitializer]</c>
/// (#2774), from the same static code its own write overrides call, so a row written outside a runner (a test's seed
/// through the store) carries exactly the runner's physical values and document.
/// </summary>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
public class PerspectiveRunnerRowFormRegistrationTests {
  private const string REGISTER = "global::Whizbang.Core.Perspectives.PerspectiveRowForms.Register<";

  private const string SOURCE = """
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using System;

namespace TestNamespace {
  public record TicketMovedEvent : IEvent {
    public Guid Id { get; init; }
  }

  [PerspectiveStorage(FieldStorageMode.Split)]
  public record SplitModel {
    [StreamId]
    public Guid Id { get; init; }

    [PhysicalField]
    public string Lane { get; init; } = "";

    public string Title { get; init; } = "";
  }

  [PerspectiveStorage(FieldStorageMode.Extracted)]
  public record ExtractedModel {
    [StreamId]
    public Guid Id { get; init; }

    [PhysicalField]
    public string Lane { get; init; } = "";
  }

  public record PlainModel {
    [StreamId]
    public Guid Id { get; init; }

    public string Title { get; init; } = "";
  }

  public class SplitPerspective : IPerspectiveFor<SplitModel, TicketMovedEvent> {
    public SplitModel Apply(SplitModel currentData, TicketMovedEvent @event) => currentData;
  }

  public class ExtractedPerspective : IPerspectiveFor<ExtractedModel, TicketMovedEvent> {
    public ExtractedModel Apply(ExtractedModel currentData, TicketMovedEvent @event) => currentData;
  }

  public class PlainPerspective : IPerspectiveFor<PlainModel, TicketMovedEvent> {
    public PlainModel Apply(PlainModel currentData, TicketMovedEvent @event) => currentData;
  }
}
""";

  private static string _runner(string name) =>
    GeneratorTestHelper.GetRequiredGeneratedSource(GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(SOURCE), name);

  [Test]
  [RequiresAssemblyFiles()]
  public async Task SplitModel_RegistersTheValuesAndTheStrip_ItsOverridesCallAsync() {
    var runner = _runner("SplitPerspectiveRunner.g.cs");

    await Assert.That(runner).Contains("internal static void _registerRowForm() =>")
      .Because("the registration runs from a [ModuleInitializer], without consumer code");
    await Assert.That(runner).Contains(REGISTER + "global::TestNamespace.SplitModel>(_physicalFieldValuesOf, _stripPhysicalFieldsOf);");
    await Assert.That(runner).Contains(
      "PhysicalFieldValues(global::TestNamespace.SplitModel model) => _physicalFieldValuesOf(model);")
      .Because("the runner's write and the registration are one piece of generated code");
    await Assert.That(runner).Contains(
      "StripPhysicalFields(global::TestNamespace.SplitModel model) => _stripPhysicalFieldsOf(model);");
    await Assert.That(runner).Contains("private static global::System.Collections.Generic.Dictionary<string, object?>? _physicalFieldValuesOf(global::TestNamespace.SplitModel model) {");
    await Assert.That(runner).Contains("private static global::TestNamespace.SplitModel _stripPhysicalFieldsOf(global::TestNamespace.SplitModel model) {");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ExtractedModel_RegistersTheValues_AndKeepsTheDocumentWholeAsync() {
    var runner = _runner("ExtractedPerspectiveRunner.g.cs");

    await Assert.That(runner).Contains(
      REGISTER + "global::TestNamespace.ExtractedModel>(_physicalFieldValuesOf, static model => model);")
      .Because("an Extracted document keeps its promoted fields");
    await Assert.That(runner).DoesNotContain("_stripPhysicalFieldsOf");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task PlainModel_RegistersNoValues_AndTheModelAsItsDocumentAsync() {
    var runner = _runner("PlainPerspectiveRunner.g.cs");

    await Assert.That(runner).Contains(
      REGISTER + "global::TestNamespace.PlainModel>(static _ => null, static model => model);")
      .Because("a model with no physical fields is registered too, so a seed can tell a read model from any other type");
    await Assert.That(runner).DoesNotContain("PhysicalFieldValues(global::");
  }
}
