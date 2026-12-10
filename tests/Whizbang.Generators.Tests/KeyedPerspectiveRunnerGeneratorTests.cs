// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

using Whizbang.Generators.Shared.Models;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The keyed perspective runner (#3013): each IRouteOne event goes to the row its RowKey names, each IRouteMany event to
/// its Change, and the runner is named as the runner registry resolves it. A declaration the generator cannot build from
/// is WHIZ194 and gets no runner.
/// </summary>
/// <tests>Whizbang.Generators/KeyedPerspectiveRunnerGenerator.cs</tests>
/// <tests>Whizbang.Generators.Shared/Models/KeyedModelDiscovery.cs</tests>
[Category("Generators")]
[Category("KeyedPerspectives")]
public class KeyedPerspectiveRunnerGeneratorTests {
  private const string RUNNER = "AssignmentRowsRunner.g.cs";

  private const string PREAMBLE = """
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public sealed record AssignmentProposed(Guid ItemId, Guid LevelId) : IEvent;
      public sealed record AssignmentApproved(Guid ItemId) : IEvent;
      public sealed record LevelRemoved(Guid LevelId) : IEvent;
      public sealed record CellWritten(Guid LevelId, Guid CriterionId, string Content) : IEvent;

      public sealed record AssignmentRow {
        [StreamId] public Guid OwnerId { get; init; }
        [RowKey(Order = 1)] public Guid ItemId { get; init; }
        public Guid? ProposedLevelId { get; init; }
        public bool IsApproved { get; init; }
      }

      """;

  private const string ASSIGNMENTS = PREAMBLE + """
      public sealed class AssignmentRows :
        IRouteOne<AssignmentRow, AssignmentProposed>,
        IRouteOne<AssignmentRow, AssignmentApproved>,
        IRouteMany<AssignmentRow, LevelRemoved> {

        public Guid RowKey(AssignmentProposed e) => e.ItemId;
        public AssignmentRow Apply(AssignmentRow current, AssignmentProposed e) => current with { ProposedLevelId = e.LevelId };

        public Guid RowKey(AssignmentApproved e) => e.ItemId;
        AssignmentRow IRouteOne<AssignmentRow, AssignmentApproved>.Apply(AssignmentRow current, AssignmentApproved e) =>
          current with { IsApproved = true };

        public RowsChange<AssignmentRow> Change(LevelRemoved e) =>
          RowsChange.Update<AssignmentRow>(
            where: r => r.ProposedLevelId == e.LevelId,
            setters: s => s.SetProperty(r => r.ProposedLevelId, (Guid?)null));
      }
      """;

  private static (GeneratorDriverRunResult Result, Compilation Output) _run(string source) =>
    GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new KeyedPerspectiveRunnerGenerator(), new PerspectiveRunnerRegistryGenerator()], source, "Keyed.Service");

  private static IEnumerable<Diagnostic> _whiz194(GeneratorDriverRunResult result) =>
    result.Diagnostics.Where(static d => d.Id == "WHIZ194");

  private static string[] _errors(Compilation output) =>
    [.. output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).Select(static d => d.ToString())];

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ARouteOneAndARouteMany_RouteEachEventAsync() {
    var (result, output) = _run(ASSIGNMENTS);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, RUNNER).Replace("\r\n", "\n");

    await Assert.That(_errors(output)).IsEmpty().Because("the runner and the registry that resolves it compile together");
    await Assert.That(code).Contains("namespace Keyed.Service.Generated;");
    await Assert.That(code).Contains(
      "internal sealed class AssignmentRowsRunner : global::Whizbang.Core.Perspectives.KeyedPerspectiveRunnerBase<global::TestApp.AssignmentRows, global::TestApp.AssignmentRow>");
    await Assert.That(code).Contains("""
            case global::TestApp.AssignmentProposed e: {
              var key = perspective.RowKey(e);
              return global::Whizbang.Core.Perspectives.KeyedRoute.One<global::TestApp.AssignmentRow>(new global::Whizbang.Core.Perspectives.KeyedRowKey(key), current => ((global::Whizbang.Core.Perspectives.IRouteOne<global::TestApp.AssignmentRow, global::TestApp.AssignmentProposed>)perspective).Apply(current, e));
            }
      """.Replace("\r\n", "\n")).Because("a one-row event is keyed by RowKey and applied through its interface, so an explicit Apply is called too");
    await Assert.That(code).Contains(
      "return global::Whizbang.Core.Perspectives.KeyedRoute.Many<global::TestApp.AssignmentRow>(((global::Whizbang.Core.Perspectives.IRouteMany<global::TestApp.AssignmentRow, global::TestApp.LevelRemoved>)perspective).Change(e));");
    await Assert.That(code).Contains("new global::TestApp.AssignmentRow { OwnerId = streamId, ItemId = (global::System.Guid)key[0] };");
    await Assert.That(code).Contains("return row with { OwnerId = streamId, ItemId = (global::System.Guid)key[0] };")
      .Because("a record's key fields are written on a copy");
    await Assert.That(code).Contains(
      "global::Whizbang.Core.Perspectives.PerspectivePhysicalFieldRegistry.Register(typeof(global::TestApp.AssignmentRow), \"ItemId\", \"item_id\", global::Whizbang.Core.Perspectives.FieldStorageMode.Extracted, isVector: false);")
      .Because("a many-row predicate on a key part reads its column");
    await Assert.That(code).Contains(
      "global::Whizbang.Core.Perspectives.KeyedReachCatalog.Register(\"TestApp.AssignmentRows\", typeof(global::TestApp.AssignmentProposed), global::Whizbang.Core.Perspectives.KeyedReach.OneRow, reapingAllowed: false);");
    await Assert.That(code).Contains(
      "global::Whizbang.Core.Perspectives.KeyedReachCatalog.Register(\"TestApp.AssignmentRows\", typeof(global::TestApp.LevelRemoved), global::Whizbang.Core.Perspectives.KeyedReach.StreamWide, reapingAllowed: false);")
      .Because("maintenance reads each route's reach from the catalog");
    await Assert.That(_whiz194(result)).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_APerspectiveThatAllowsReapedManyRowRoutes_RegistersItsRoutesAsReapableAsync() {
    var source = ASSIGNMENTS.Replace("public sealed class AssignmentRows :", "[Whizbang.Core.Attributes.DangerouslyAllowManyRowRoutesOfReapedEvents]\n      public sealed class AssignmentRows :");
    var (result, _) = _run(source);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, RUNNER);

    await Assert.That(code).Contains("typeof(global::TestApp.LevelRemoved), global::Whizbang.Core.Perspectives.KeyedReach.StreamWide, reapingAllowed: true);");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_TheRegistry_ResolvesTheRunner_AndGivesTheModelNoFoldOnReadAsync() {
    var (result, _) = _run(ASSIGNMENTS);
    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveRunnerRegistry.g.cs");

    await Assert.That(registry).Contains("\"TestApp.AssignmentRows\" => serviceProvider.GetRequiredService<AssignmentRowsRunner>()");
    await Assert.That(registry).DoesNotContain("IStreamModel<global::TestApp.AssignmentRow>")
      .Because("a keyed model has many rows per stream, so there is no one row to fold on read");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ATwoPartKey_PassesBothPartsInOrderAsync() {
    var source = PREAMBLE + """
        public sealed record LevelCell {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 2)] public Guid CriterionId { get; init; }
          [RowKey(Order = 1)] public Guid LevelId { get; init; }
          public string Content { get; init; } = "";
        }

        public sealed class LevelCells : IRouteOne<LevelCell, CellWritten> {
          public static (Guid LevelId, Guid CriterionId) RowKey(CellWritten e) => (e.LevelId, e.CriterionId);
          public LevelCell Apply(LevelCell current, CellWritten e) => current with { Content = e.Content };
        }
        """;
    var (result, output) = _run(source);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, "LevelCellsRunner.g.cs");

    await Assert.That(code).Contains("var key = global::TestApp.LevelCells.RowKey(e);").Because("a static RowKey is called on the type");

    await Assert.That(_errors(output)).IsEmpty();
    await Assert.That(code).Contains("new global::Whizbang.Core.Perspectives.KeyedRowKey(key.Item1, key.Item2)");
    await Assert.That(code).Contains("OwnerId = streamId, LevelId = (global::System.Guid)key[0], CriterionId = (global::System.Guid)key[1]")
      .Because("the parts follow their [RowKey] order, not their declaration order");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AClassModel_HasItsKeyFieldsAssignedInPlaceAsync() {
    var source = PREAMBLE + """
        public sealed class Tag {
          [StreamId] public Guid OwnerId { get; set; }
          [RowKey(Order = 1)] public string Name { get; set; } = "";
          [RowKey(Order = 2)] public int Slot { get; set; }
          public long Uses { get; set; }
        }
        public sealed record TagUsed(string Name, int Slot) : IEvent;

        public sealed class Tags : IKeyedPerspective<Tag>, IRouteOne<Tag, TagUsed> {
          public (string Name, int Slot) RowKey(TagUsed e) => (e.Name, e.Slot);
          public Tag Apply(Tag current, TagUsed e) => new() { Uses = current.Uses + 1 };
        }
        """;
    var (result, output) = _run(source);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, "TagsRunner.g.cs");

    await Assert.That(_errors(output)).IsEmpty();
    await Assert.That(code).Contains("row.OwnerId = streamId;");
    await Assert.That(code).Contains("row.Name = (string)key[0];");
    await Assert.That(code).Contains("row.Slot = (int)key[1];");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ANestedPerspective_IsNamedAsTheRegistryNamesItAsync() {
    var source = PREAMBLE + """
        public static class Outer {
          public sealed class Rows : IRouteMany<AssignmentRow, LevelRemoved> {
            public RowsChange<AssignmentRow> Change(LevelRemoved e) => RowsChange.Delete<AssignmentRow>(r => r.ProposedLevelId == e.LevelId);
          }
        }
        """;
    var (result, output) = _run(source);

    await Assert.That(_errors(output)).IsEmpty();
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "OuterRowsRunner.g.cs")).IsNotNull();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AClassThatRoutesNothing_GeneratesNothingAsync() {
    var source = PREAMBLE + """
        public abstract class AbstractRows : IRouteMany<AssignmentRow, LevelRemoved> {
          public abstract RowsChange<AssignmentRow> Change(LevelRemoved e);
        }
        public sealed class Plain : IDisposable { public void Dispose() { } }
        """;
    var (result, _) = _run(source);

    await Assert.That(GeneratorTestHelper.GetAllGeneratedSources(result).Where(s => s.FileName.EndsWith("Runner.g.cs", StringComparison.Ordinal)))
      .IsEmpty();
    await Assert.That(KeyedPerspectiveRunnerGenerator.IsClassWithBaseListCandidate(
      Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseCompilationUnit("class A {}").Members[0])).IsFalse();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ARouteOneWithNoRowKey_ReportsWhiz194AndGeneratesNoRunnerAsync() {
    var source = PREAMBLE + """
        public sealed class AssignmentRows : IRouteOne<AssignmentRow, AssignmentProposed> {
          public AssignmentRow Apply(AssignmentRow current, AssignmentProposed e) => current with { ProposedLevelId = e.LevelId };
        }
        """;
    var (result, _) = _run(source);

    var reported = _whiz194(result).Single();
    await Assert.That(reported.Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(reported.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .IsEqualTo("Keyed perspective 'AssignmentRows' over 'AssignmentRow' cannot be generated: no RowKey(AssignmentProposed) method; an IRouteOne event's row is picked by a RowKey method on the perspective");
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, RUNNER)).IsNull();
  }

  [Test]
  [Arguments("public string RowKey(AssignmentProposed e) => \"\";", "RowKey(AssignmentProposed) returns string; it returns the row-key part's type")]
  [Arguments("public Guid RowKey(AssignmentApproved e) => e.ItemId;", "no RowKey(AssignmentProposed) method")]
  [RequiresAssemblyFiles]
  public async Task Generator_ARowKeyThatDoesNotReturnThePart_ReportsWhiz194Async(string rowKey, string reason) {
    var source = PREAMBLE + $$"""
        public sealed class AssignmentRows : IRouteOne<AssignmentRow, AssignmentProposed> {
          {{rowKey}}
          public AssignmentRow Apply(AssignmentRow current, AssignmentProposed e) => current;
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains(reason);
  }

  [Test]
  [Arguments("public Guid RowKey(CellWritten e) => e.LevelId;")]
  [Arguments("public (Guid, string) RowKey(CellWritten e) => (e.LevelId, e.Content);")]
  [RequiresAssemblyFiles]
  public async Task Generator_ATwoPartRowKeyThatIsNotATupleOfTheParts_ReportsWhiz194Async(string rowKey) {
    var source = PREAMBLE + $$"""
        public sealed record LevelCell {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public Guid LevelId { get; init; }
          [RowKey(Order = 2)] public Guid CriterionId { get; init; }
        }
        public sealed class LevelCells : IRouteOne<LevelCell, CellWritten> {
          {{rowKey}}
          public LevelCell Apply(LevelCell current, CellWritten e) => current;
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("it returns a tuple of the row-key parts' types in [RowKey] order");
  }

  [Test]
  [Arguments("Whizbang.Data.Dapper.Postgres", false, true)]
  [Arguments("Whizbang.Data.Dapper.Postgres", true, false)]
  [Arguments("Whizbang.Data.Dapper.Sqlite", false, true)]
  [RequiresAssemblyFiles]
  public async Task Generator_AKeyedPerspectiveOnTheDapperDriver_ReportsWhiz205Async(string dapper, bool alsoEfCore, bool reported) {
    // Empty assemblies with the drivers' names: what the generator reads is which drivers the project references.
    static MetadataReference named(string name) =>
      Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name, options: new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
        .ToMetadataReference();
    List<MetadataReference> references = [named(dapper)];
    if (alsoEfCore) {
      references.Add(named("Whizbang.Data.EFCore.Postgres"));
    }

    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new KeyedPerspectiveRunnerGenerator()], ASSIGNMENTS, "Keyed.Service", references);
    var whiz205 = result.Diagnostics.Where(static d => d.Id == "WHIZ205").ToList();

    await Assert.That(whiz205.Count).IsEqualTo(reported ? 1 : 0);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, RUNNER) is null).IsEqualTo(reported);
    if (reported) {
      await Assert.That(whiz205[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
      await Assert.That(whiz205[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture))
        .IsEqualTo("Keyed perspective 'AssignmentRows' over 'AssignmentRow' needs the EF Core PostgreSQL driver: this project uses the Dapper driver, which has no keyed store, table or typed lookups");
    }
  }

  [Test]
  [Arguments("internal Row() { }", false)]
  [Arguments("public Row(int x) { }", true)]
  [RequiresAssemblyFiles]
  public async Task Generator_AModelsConstructors_DecideWhetherANewRowCanBeMadeAsync(string constructor, bool reported) {
    var source = PREAMBLE + $$"""
        public sealed record Row {
          {{constructor}}
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public Guid ItemId { get; init; }
        }
        public sealed class Rows : IRouteMany<Row, LevelRemoved> {
          public RowsChange<Row> Change(LevelRemoved e) => RowsChange.Delete<Row>(r => true);
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Any()).IsEqualTo(reported);
    await Assert.That(KeyedModelDiscovery.HasRowKeys(null)).IsFalse();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ACompilationWithNoAssemblyName_GeneratesIntoTheCoreNamespaceAsync() {
    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences([new KeyedPerspectiveRunnerGenerator()], ASSIGNMENTS, null!);

    await Assert.That(GeneratorTestHelper.GetRequiredGeneratedSource(result, RUNNER)).Contains("namespace Whizbang.Core.Generated;");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AStronglyTypedIdAndAnEnumPart_AreKeyPartsAsync() {
    var source = PREAMBLE + """
        public enum SlotKind { Morning = 1, Evening = 2 }
        public readonly record struct SeatId(Guid Value) {
          public static SeatId From(Guid value) => new(value);
        }
        public sealed record SeatUsed(Guid SeatId, SlotKind Kind) : IEvent;
        public sealed record Seat {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public SeatId SeatId { get; init; }
          [RowKey(Order = 2)] public SlotKind Kind { get; init; }
          [RowKey(Order = 3)] public long Serial { get; init; }
        }
        public sealed class Seats : IRouteOne<Seat, SeatUsed> {
          public static (SeatId SeatId, SlotKind Kind, long Serial) RowKey(SeatUsed e) => (SeatId.From(e.SeatId), e.Kind, 1L);
          public Seat Apply(Seat current, SeatUsed e) => current;
        }
        """;
    var (result, output) = _run(source);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, "SeatsRunner.g.cs");

    await Assert.That(_errors(output)).IsEmpty();
    await Assert.That(_whiz194(result)).IsEmpty();
    await Assert.That(code).Contains("SeatId = (global::TestApp.SeatId)key[0], Kind = (global::TestApp.SlotKind)key[1], Serial = (long)key[2]");
  }

  [Test]
  [Arguments("public (Guid, Guid) RowKey(CellWritten e) => (e.LevelId, e.CriterionId);")]
  [Arguments("public (Guid CriterionId, Guid LevelId) RowKey(CellWritten e) => (e.CriterionId, e.LevelId);")]
  [Arguments("public (Guid LevelId, Guid Item2) RowKey(CellWritten e) => (e.LevelId, e.CriterionId);")]
  [RequiresAssemblyFiles]
  public async Task Generator_ATwoPartRowKeyWhoseElementsAreNotNamedAfterTheParts_ReportsWhiz194Async(string rowKey) {
    var source = PREAMBLE + $$"""
        public sealed record LevelCell {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public Guid LevelId { get; init; }
          [RowKey(Order = 2)] public Guid CriterionId { get; init; }
        }
        public sealed class LevelCells : IRouteOne<LevelCell, CellWritten> {
          {{rowKey}}
          public LevelCell Apply(LevelCell current, CellWritten e) => current;
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("name its elements after the row-key parts in [RowKey] order: (LevelId, CriterionId)");
  }

  [Test]
  [Arguments("public Guid OwnerId { get; init; } [RowKey(Order = 1)] public Guid ItemId { get; init; }", "the model has no [StreamId] property")]
  [Arguments("[StreamId] public string OwnerId { get; init; } = \"\"; [RowKey(Order = 1)] public Guid ItemId { get; init; }", "the [StreamId] property OwnerId is a string; a keyed model's stream id is a Guid")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } public Guid ItemId { get; init; }", "the model has no [RowKey] property")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 2)] public Guid ItemId { get; init; }", "the [RowKey] orders must run 1, 2, 3")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey] public Guid ItemId { get; init; }", "the [RowKey] orders must run 1, 2, 3")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public Guid? ItemId { get; init; }", "the row-key part ItemId is a Guid?; a part is a Guid, string, int, long, an enumeration or a strongly typed id over one of them (a public Value and a static From), not nullable")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public NoFrom ItemId { get; init; }", "the row-key part ItemId is a NoFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public StaticValue ItemId { get; init; }", "the row-key part ItemId is a StaticValue;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public HiddenValue ItemId { get; init; }", "the row-key part ItemId is a HiddenValue;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public InstanceFrom ItemId { get; init; }", "the row-key part ItemId is a InstanceFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public HiddenFrom ItemId { get; init; }", "the row-key part ItemId is a HiddenFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public TwoArgFrom ItemId { get; init; }", "the row-key part ItemId is a TwoArgFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public OtherArgFrom ItemId { get; init; }", "the row-key part ItemId is a OtherArgFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public OtherReturnFrom ItemId { get; init; }", "the row-key part ItemId is a OtherReturnFrom;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public DoubleId ItemId { get; init; }", "the row-key part ItemId is a DoubleId;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public System.DateTime ItemId { get; init; }", "the row-key part ItemId is a DateTime;")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public Guid ItemId { get; init; } [PhysicalField] public string Name { get; init; } = \"\";", "promoted fields on a keyed model are not supported yet")]
  [Arguments("[StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public Guid ItemId { get; init; } private Row(int x) { }", "no accessible parameterless constructor")]
  [RequiresAssemblyFiles]
  public async Task Generator_AModelItCannotKey_ReportsWhiz194Async(string members, string reason) {
    var source = PREAMBLE + $$"""
        public sealed record Row {
          {{members}}
        }
        public readonly record struct NoFrom(Guid Value);
        public readonly record struct DoubleId(double Value) {
          public static DoubleId From(double value) => new(value);
        }
        public readonly struct StaticValue { public static Guid Value => Guid.Empty; public static StaticValue From(Guid value) => default; }
        public readonly struct HiddenValue { private Guid Value => Guid.Empty; public static HiddenValue From(Guid value) => default; }
        public readonly record struct InstanceFrom(Guid Value) { public InstanceFrom From(Guid value) => this; }
        public readonly record struct HiddenFrom(Guid Value) { private static HiddenFrom From(Guid value) => default; }
        public readonly record struct TwoArgFrom(Guid Value) { public static TwoArgFrom From(Guid value, int x) => default; }
        public readonly record struct OtherArgFrom(Guid Value) { public static OtherArgFrom From(string value) => default; }
        public readonly record struct OtherReturnFrom(Guid Value) { public static Guid From(Guid value) => value; }
        public sealed class Rows : IRouteMany<Row, LevelRemoved> {
          public RowsChange<Row> Change(LevelRemoved e) => RowsChange.Delete<Row>(r => true);
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains(reason);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "RowsRunner.g.cs")).IsNull();
  }

  [Test]
  [Arguments("{ get; init; }", "{ get; set; }")]
  [Arguments("{ get; set; }", "{ get; init; }")]
  [Arguments("{ get; set; }", "{ get; }")]
  [RequiresAssemblyFiles]
  public async Task Generator_AClassModelWithAKeyItCannotSet_ReportsWhiz194Async(string streamAccessors, string keyAccessors) {
    var source = PREAMBLE + $$"""
        public sealed class Row {
          [StreamId] public Guid OwnerId {{streamAccessors}}
          [RowKey(Order = 1)] public Guid ItemId {{keyAccessors}}
        }
        public sealed class Rows : IRouteMany<Row, LevelRemoved> {
          public RowsChange<Row> Change(LevelRemoved e) => RowsChange.Delete<Row>(r => true);
        }
        """;
    var (result, _) = _run(source);

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("the key properties cannot be set after Apply");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_APerspectiveThatAlsoImplementsIPerspectiveFor_ReportsWhiz194Async() {
    var source = PREAMBLE + """
        public sealed class AssignmentRows : IRouteMany<AssignmentRow, LevelRemoved>, IPerspectiveFor<AssignmentRow, AssignmentApproved> {
          public RowsChange<AssignmentRow> Change(LevelRemoved e) => RowsChange.Delete<AssignmentRow>(r => true);
          public AssignmentRow Apply(AssignmentRow current, AssignmentApproved e) => current;
        }
        """;
    var (result, _) = GeneratorTestHelper.RunGeneratorWithFullReferences(new KeyedPerspectiveRunnerGenerator(), source, "Keyed.Service");

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("it does not also implement IPerspectiveFor");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_APerspectiveThatKeysTwoModels_ReportsWhiz194Async() {
    var source = PREAMBLE + """
        public sealed record Other {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public Guid ItemId { get; init; }
        }
        public sealed class Both : IRouteMany<AssignmentRow, LevelRemoved>, IRouteMany<Other, LevelRemoved> {
          RowsChange<AssignmentRow> IRouteMany<AssignmentRow, LevelRemoved>.Change(LevelRemoved e) => RowsChange.Delete<AssignmentRow>(r => true);
          RowsChange<Other> IRouteMany<Other, LevelRemoved>.Change(LevelRemoved e) => RowsChange.Delete<Other>(r => true);
        }
        """;
    var (result, _) = GeneratorTestHelper.RunGeneratorWithFullReferences(new KeyedPerspectiveRunnerGenerator(), source, "Keyed.Service");

    await Assert.That(_whiz194(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("a keyed perspective keys one model");
  }
}
