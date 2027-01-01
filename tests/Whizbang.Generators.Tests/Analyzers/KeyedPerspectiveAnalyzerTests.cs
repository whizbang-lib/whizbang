// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// The keyed perspective rules the runner generator cannot see from declarations (#3013): key properties assigned in an
/// Apply or a many-row setter (WHIZ199), a many-row route of a superseding or ephemeral event (WHIZ203), and a many-row
/// predicate that reads every row of its stream (WHIZ204).
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#build-checks</docs>
[Category("Analyzers")]
public class KeyedPerspectiveAnalyzerTests {
  private static string _source(
      string apply = "current with { Note = e.Note }",
      string change = "RowsChange.Update<Row>(where: r => r.LevelId == e.LevelId, setters: s => s.SetProperty(r => r.Note, \"x\"))",
      string removedAttributes = "",
      string perspectiveAttributes = "") => $$"""
      using System;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record Row {
        [StreamId] public Guid OwnerId { get; init; }
        [RowKey(Order = 1)] public Guid LevelId { get; init; }
        [RowKey(Order = 2)] public Guid ItemId { get; init; }
        public string Note { get; init; } = "";
        [Indexed] public string Tag { get; init; } = "";
        public int Count { get; set; }
      }

      public record Noted([property: StreamId] Guid OwnerId, Guid LevelId, Guid ItemId, string Note) : IEvent;

      {{removedAttributes}}
      public record Removed([property: StreamId] Guid OwnerId, Guid LevelId, string Tag) : IEvent;

      {{perspectiveAttributes}}
      public sealed class Rows : IRouteOne<Row, Noted>, IRouteMany<Row, Removed> {
        public static (Guid LevelId, Guid ItemId) RowKey(Noted e) => (e.LevelId, e.ItemId);

        public Row Apply(Row current, Noted e) => {{apply}};

        public RowsChange<Row> Change(Removed e) => {{change}};

        // Not a route's method: never analyzed.
        public Row Apply(Row current) => current with { OwnerId = Guid.Empty };
      }
      """;

  private static async Task<List<Diagnostic>> _diagnosticsAsync(string source, string id) =>
    [.. (await AnalyzerTestHelper.GetDiagnosticsAsync<KeyedPerspectiveAnalyzer>(source)).Where(d => d.Id == id)];

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnOrdinaryKeyedPerspective_ReportsNothingAsync() {
    var all = await AnalyzerTestHelper.GetDiagnosticsAsync<KeyedPerspectiveAnalyzer>(_source());

    await Assert.That(all.Where(d => d.Id is "WHIZ199" or "WHIZ203" or "WHIZ204")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("current with { LevelId = e.LevelId }", "LevelId")]
  [Arguments("current with { OwnerId = e.OwnerId, Note = e.Note }", "OwnerId")]
  [Arguments("new Row { ItemId = e.ItemId }", "ItemId")]
  public async Task AnApplyThatAssignsAKeyProperty_ReportsWHIZ199Async(string apply, string property) {
    var reported = await _diagnosticsAsync(_source(apply: apply), "WHIZ199");

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    var message = reported[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(message).Contains($"'{property}'");
    await Assert.That(message).Contains("Apply(Noted)");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnApplyThatSetsAKeyPropertyInAStatementBody_ReportsWHIZ199Async() {
    var source = _source().Replace(
      "public Row Apply(Row current, Noted e) => current with { Note = e.Note };",
      "public Row Apply(Row current, Noted e) { var row = current with { }; row.Count = 1; return row; }");
    var assigned = await _diagnosticsAsync(source, "WHIZ199");

    await Assert.That(assigned).IsEmpty().Because("Count is not a key property");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AChangeThatSetsAKeyProperty_ReportsWHIZ199Async() {
    var reported = await _diagnosticsAsync(
      _source(change: "RowsChange.Update<Row>(r => r.LevelId == e.LevelId, s => s.SetProperty(r => r.Note, \"x\").SetProperty(r => r.ItemId, Guid.Empty))"),
      "WHIZ199");

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("Change(Removed)");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("[Superseding]", "[Superseding]")]
  [Arguments("[Ephemeral]", "ephemeral")]
  public async Task AManyRowRouteOfAReapedEvent_ReportsWHIZ203_UnlessDangerouslyAllowedAsync(string attribute, string kind) {
    var reported = await _diagnosticsAsync(_source(removedAttributes: attribute), "WHIZ203");
    var allowed = await _diagnosticsAsync(
      _source(removedAttributes: attribute, perspectiveAttributes: "[DangerouslyAllowManyRowRoutesOfReapedEvents]"), "WHIZ203");

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains($"'Removed', which is {kind}");
    await Assert.That(allowed).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("r => r.ItemId == e.LevelId", true)]
  [Arguments("r => r.Note == e.Tag", true)]
  [Arguments("r => r.LevelId == e.LevelId && r.Note == e.Tag", false)]
  [Arguments("r => r.Tag == e.Tag", false)]
  public async Task AManyRowPredicateThatSkipsTheLeadingKeyPart_ReportsWHIZ204Async(string predicate, bool reported) {
    var update = await _diagnosticsAsync(
      _source(change: $"RowsChange.Update<Row>(where: {predicate}, setters: s => s.SetProperty(r => r.Note, \"x\"))"), "WHIZ204");
    var delete = await _diagnosticsAsync(_source(change: $"RowsChange.Delete<Row>({predicate})"), "WHIZ204");

    await Assert.That(update.Count).IsEqualTo(reported ? 1 : 0);
    await Assert.That(delete.Count).IsEqualTo(reported ? 1 : 0);
    if (reported) {
      await Assert.That(update[0].Severity).IsEqualTo(DiagnosticSeverity.Info);
      await Assert.That(update[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'LevelId', the leading row-key part");
    }
  }

  /// <summary>
  /// Shapes the analyzer passes over without a report: a model with no key properties, a model whose only key is the
  /// stream, an abstract Apply, a SetProperty whose selector is not a lambda, and a key property of a base model.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task ShapesWithNothingToCheck_ReportNothing_AndABaseModelsKeyIsStillAKeyAsync() {
    const string source = """
      using System;
      using System.Linq.Expressions;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record Plain { public string Note { get; init; } = ""; }
      public record StreamOnly { [StreamId] public Guid OwnerId { get; init; } public string Note { get; init; } = ""; }
      public record BaseRow { [StreamId] public Guid OwnerId { get; init; } [RowKey(Order = 1)] public Guid ItemId { get; init; } }
      public record DerivedRow : BaseRow { public string Note { get; init; } = ""; }

      public record E1(Guid Id) : IEvent;
      public record E2(Guid Id) : IEvent;
      public record E3(Guid Id) : IEvent;
      public record E4(Guid Id) : IEvent;
      public record E5(Guid Id) : IEvent;

      public abstract class Rows : IRouteOne<Plain, E1>, IRouteMany<StreamOnly, E2>, IRouteOne<DerivedRow, E3>, IRouteMany<DerivedRow, E4>, IRouteOne<StreamOnly, E5> {
        public static Guid RowKey(E1 e) => e.Id;
        public abstract Plain Apply(Plain current, E1 e);
        public static Guid RowKey(E5 e) => e.Id;
        public abstract StreamOnly Apply(StreamOnly current, E5 e);
        public RowsChange<StreamOnly> Change(E2 e) => RowsChange.Delete<StreamOnly>(r => r.Note == "x");
        public static Guid RowKey(E3 e) => e.Id;
        public DerivedRow Apply(DerivedRow current, E3 e) => current with { ItemId = e.Id };
        public RowsChange<DerivedRow> Change(E4 e) {
          Expression<Func<DerivedRow, string>> selector = r => r.Note;
          return RowsChange.Update<DerivedRow>(r => r.ItemId == e.Id, s => s.SetProperty(selector, "x").SetProperty());
        }
      }
      """;
    var all = await AnalyzerTestHelper.GetDiagnosticsAsync<KeyedPerspectiveAnalyzer>(source);

    var reported = all.Where(d => d.Id is "WHIZ199" or "WHIZ203" or "WHIZ204").ToList();
    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'ItemId', a key property of 'DerivedRow'");
  }
}
