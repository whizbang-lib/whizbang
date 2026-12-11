// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using TUnit.Assertions.Extensions;
using Whizbang.Generators.Analyzers;
using Whizbang.Generators.CodeFixes;

namespace Whizbang.Generators.Tests.CodeFixes;

/// <summary>
/// The keyed perspective code fixes (#3013): WHIZ199's "Remove the key assignment" and WHIZ194's "Name the RowKey tuple
/// after the key parts". WHIZ203 has no single fix (an ordinary event, a one-row route, or the dangerous override are
/// different decisions), so it offers none.
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#build-checks</docs>
[Category("Analyzers")]
public class KeyedPerspectiveCodeFixProviderTests {
  private static string _source(string apply, string change) => $$"""
    using System;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;

    namespace TestApp;

    public record Row {
      [StreamId] public Guid OwnerId { get; init; }
      [RowKey(Order = 1)] public Guid LevelId { get; init; }
      [RowKey(Order = 2)] public Guid ItemId { get; init; }
      public string Note { get; init; } = "";
      public int Count { get; set; }
    }

    public record Noted(Guid OwnerId, Guid LevelId, Guid ItemId, string Note) : IEvent;
    public record Removed(Guid OwnerId, Guid LevelId) : IEvent;

    public sealed class Rows : IRouteOne<Row, Noted>, IRouteMany<Row, Removed> {
      public static (Guid LevelId, Guid ItemId) RowKey(Noted e) => (e.LevelId, e.ItemId);

      public Row Apply(Row current, Noted e) {{apply}}

      public RowsChange<Row> Change(Removed e) => {{change}};
    }
    """;

  private static readonly string[] _whiz199 = ["WHIZ199"];

  private const string PLAIN_CHANGE = "RowsChange.Delete<Row>(r => r.LevelId == e.LevelId)";

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("=> current with { Note = e.Note, LevelId = e.LevelId };", "=> current with { Note = e.Note };")]
  [Arguments("=> new Row { ItemId = e.ItemId, Note = e.Note };", "=> new Row { Note = e.Note };")]
  [Arguments("{ var row = current with { Note = e.Note }; row = row with { }; return row; }", null)]
  public async Task RemoveTheKeyAssignment_InAnApplyInitializer_RemovesTheEntryAsync(string apply, string? expected) {
    var fixedSource = await _fix199Async(_source(apply, PLAIN_CHANGE));

    if (expected is null) {
      await Assert.That(fixedSource).IsNull().Because("no key is assigned, so nothing is reported");
      return;
    }
    await Assert.That(fixedSource!.Replace(" ", "")).Contains(expected.Replace(" ", ""));
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task RemoveTheKeyAssignment_AStatement_IsRemovedAsync() {
    var source = _source("{ var row = new Row(); row.Count = 1; return row; }", PLAIN_CHANGE)
      .Replace("[StreamId] public Guid OwnerId { get; init; }", "[StreamId] public Guid OwnerId { get; set; }")
      .Replace("row.Count = 1;", "row.OwnerId = e.OwnerId; row.Count = 1;");

    var fixedSource = await _fix199Async(source);

    await Assert.That(fixedSource).DoesNotContain("row.OwnerId = e.OwnerId;");
    await Assert.That(fixedSource).Contains("row.Count = 1;");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task RemoveTheKeyAssignment_ASetPropertyCall_IsRemovedFromTheChainAsync() {
    var fixedSource = await _fix199Async(_source("=> current;",
      "RowsChange.Update<Row>(r => r.LevelId == e.LevelId, s => s.SetProperty(r => r.Note, \"x\").SetProperty(r => r.ItemId, Guid.Empty))"));

    await Assert.That(fixedSource).Contains("s => s.SetProperty(r => r.Note, \"x\"))");
    await Assert.That(fixedSource).DoesNotContain("r => r.ItemId");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task RemoveTheKeyAssignment_OnANodeItCannotRemove_OffersNothingAsync() {
    using var workspace = new AdhocWorkspace();
    var document = _document(workspace, _source("=> current;", PLAIN_CHANGE));
    var tree = (await document.GetSyntaxTreeAsync())!;
    var other = Diagnostic.Create(KeyedPerspectiveAnalyzer.KeyPropertyAssigned,
      Location.Create(tree, new TextSpan((await tree.GetTextAsync()).ToString().IndexOf("public sealed class", StringComparison.Ordinal), 6)),
      "Rows", "LevelId", "Row", "Apply(Noted)");

    await Assert.That(await _actionsAsync(new KeyedKeyAssignmentCodeFixProvider(), document, other)).IsEmpty();
    // An assignment that is neither an initializer entry nor a statement, and a call that is not a member's, are left alone.
    using var shapesWorkspace = new AdhocWorkspace();
    var shapes = _document(shapesWorkspace, _source("{ var n = 0; var m = n = 1; return current with { Note = Get() }; } static string Get() => \"\";", PLAIN_CHANGE));
    var shapesTree = (await shapes.GetSyntaxTreeAsync())!;
    var shapesText = (await shapesTree.GetTextAsync()).ToString();
    foreach (var (text, length) in new[] { ("n = 1", 5), ("Get()", 5) }) {
      var at = Diagnostic.Create(KeyedPerspectiveAnalyzer.KeyPropertyAssigned,
        Location.Create(shapesTree, new TextSpan(shapesText.IndexOf(text, StringComparison.Ordinal), length)), "Rows", "LevelId", "Row", "Apply(Noted)");
      await Assert.That(await _actionsAsync(new KeyedKeyAssignmentCodeFixProvider(), shapes, at)).IsEmpty();
    }
    await Assert.That(new KeyedKeyAssignmentCodeFixProvider().FixableDiagnosticIds).IsEquivalentTo(_whiz199);
    await Assert.That(new KeyedKeyAssignmentCodeFixProvider().GetFixAllProvider()).IsNotNull();
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("(Guid, Guid)", "(Guid LevelId, Guid ItemId)")]
  [Arguments("(Guid A, Guid B)", "(Guid LevelId, Guid ItemId)")]
  public async Task NameTheRowKeyTuple_NamesEachElementAfterItsPartAsync(string written, string expected) {
    using var workspace = new AdhocWorkspace();
    var document = _document(workspace, _source("=> current;", PLAIN_CHANGE).Replace("(Guid LevelId, Guid ItemId) RowKey", written + " RowKey"));
    var diagnostic = await _whiz194Async(document, "RowKey(Noted) returns (Guid, Guid); " + KeyedRowKeyTupleNamesCodeFixProvider.REASON + " in [RowKey] order: (LevelId, ItemId)");

    var actions = await _actionsAsync(new KeyedRowKeyTupleNamesCodeFixProvider(), document, diagnostic);
    var fixedSource = await _appliedAsync(actions.Single());

    await Assert.That(actions.Single().Title).IsEqualTo("Name the RowKey tuple after the key parts");
    await Assert.That(fixedSource).Contains($"public static {expected} RowKey(Noted e)");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task NameTheRowKeyTuple_IsOfferedOnlyForTheNamingReason_AndChangesNothingWithoutARouteOneAsync() {
    using var workspace = new AdhocWorkspace();
    var document = _document(workspace, _source("=> current;", PLAIN_CHANGE));
    var otherReason = await _whiz194Async(document, "no RowKey(Noted) method");
    var naming = await _whiz194Async(document, KeyedRowKeyTupleNamesCodeFixProvider.REASON);
    using var otherWorkspace = new AdhocWorkspace();
    var noRouteOne = _document(otherWorkspace, _source("=> current;", PLAIN_CHANGE)
      .Replace("IRouteOne<Row, Noted>, ", "").Replace("public Row Apply(Row current, Noted e) => current;", ""));
    var onlyMany = await _whiz194Async(noRouteOne, KeyedRowKeyTupleNamesCodeFixProvider.REASON);

    await Assert.That(await _actionsAsync(new KeyedRowKeyTupleNamesCodeFixProvider(), document, otherReason)).IsEmpty();
    var unchanged = await _appliedAsync((await _actionsAsync(new KeyedRowKeyTupleNamesCodeFixProvider(), noRouteOne, onlyMany)).Single());
    await Assert.That(unchanged).IsEqualTo((await noRouteOne.GetTextAsync()).ToString());
    await Assert.That(new KeyedRowKeyTupleNamesCodeFixProvider().GetFixAllProvider()).IsNull();
    await Assert.That(new KeyedRowKeyTupleNamesCodeFixProvider().FixableDiagnosticIds.Single()).IsEqualTo("WHIZ194");
    await Assert.That((await _actionsAsync(new KeyedRowKeyTupleNamesCodeFixProvider(), document, naming)).Count).IsEqualTo(1);
  }

  private static Document _document(AdhocWorkspace workspace, string source) {
    var references = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences("").References;
    var project = workspace.AddProject("TestProject", LanguageNames.CSharp)
      .WithMetadataReferences(references)
      .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    return project.AddDocument("Rows.cs", SourceText.From(source));
  }

  private static async Task<Diagnostic> _whiz194Async(Document document, string reason) {
    var tree = (await document.GetSyntaxTreeAsync())!;
    var at = (await tree.GetTextAsync()).ToString().IndexOf("Rows :", StringComparison.Ordinal);
    return Diagnostic.Create(DiagnosticDescriptors.KeyedPerspectiveCannotBeGenerated,
      Location.Create(tree, new TextSpan(at, 4)), "Rows", "Row", reason);
  }

  // The source after the first WHIZ199 the analyzer reports is fixed, or null when it reports none.
  private static async Task<string?> _fix199Async(string source) {
    using var workspace = new AdhocWorkspace();
    var document = _document(workspace, source);
    var compilation = (await document.Project.GetCompilationAsync())!;
    var diagnostics = await compilation.WithAnalyzers([new KeyedPerspectiveAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    if (diagnostics.FirstOrDefault(d => d.Id == "WHIZ199") is not { } diagnostic) {
      return null;
    }
    var actions = await _actionsAsync(new KeyedKeyAssignmentCodeFixProvider(), document, diagnostic);
    await Assert.That(actions.Single().Title).IsEqualTo("Remove the key assignment");
    return await _appliedAsync(actions.Single());
  }

  private static async Task<string> _appliedAsync(CodeAction action) {
    var operations = await action.GetOperationsAsync(CancellationToken.None);
    var solution = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution;
    return (await solution.Projects.Single().Documents.Single().GetTextAsync()).ToString();
  }

  private static async Task<List<CodeAction>> _actionsAsync(CodeFixProvider provider, Document document, Diagnostic diagnostic) {
    var actions = new List<CodeAction>();
    await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None));
    return actions;
  }
}
