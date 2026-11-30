// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2663, the paths beside the projected document that read or write a promoted column holding dictionaries: a
/// whole-row read, filters on the column (containment on an object member, a dictionary key, a member under a key),
/// a filter, a sort and a grouping written over the projected model, a projection of the column alone or in an
/// anonymous object, an aggregate over the projection, an Extracted model's projection, and an update of the column
/// on either write path. None of them built a database array of the columns; each is locked here so one that starts to
/// fails the same way the projected document did.
/// </summary>
public partial class SplitProjectionShapesIntegrationTests {
  private static IQueryable<PerspectiveRow<TModel>> _rows<TModel>(DbContext context) where TModel : class =>
    new EFCorePostgresLensQuery<TModel>(context, _table<TModel>(context)).Scope(Core.Lenses.QueryScope.Global).Query;

  [Test]
  public async Task TheReportedShape_AWholeRowRead_HydratesThePromotedDictionariesAsync() {
    var id = await _writeCatalogAsync();
    await using var context = _context();

    var row = await _rows<SplitCatalogView>(context).SingleAsync(r => r.Id == id);
    var viaStore = await new EFCorePostgresPerspectiveStore<SplitCatalogView>(context, _table<SplitCatalogView>(context))
      .GetByStreamIdAsync(id);

    await _assertSelectionAsync(row.Data.Selection, "a whole row is hydrated from its columns");
    await _assertSelectionAsync(viaStore!.Selection, "the store's read is hydrated the same way");
  }

  [Test]
  public async Task TheReportedShape_FiltersOnThePromotedColumn_AreContainmentTestsAsync() {
    var id = await _writeCatalogAsync();
    await using var context = _context();
    var rows = _rows<SplitCatalogView>(context);

    var byMember = await rows.Where(r => r.Data.Selection.Mode == "Narrowed").Select(r => r.Data).ToListAsync();
    var byNestedKey = await rows.Where(r => r.Data.Selection.Fixed!.Artwork["front"] == _artwork).Select(r => r.Data).ToListAsync();
    var byMemberUnderAKey = await rows.Where(r => r.Data.Selection.Fixed!.Zones["body"].Code == "oak").Select(r => r.Data).ToListAsync();
    var none = await rows.Where(r => r.Data.Selection.Fixed!.Artwork["front"] == _ref).Select(r => r.Data).ToListAsync();

    await Assert.That(byMember.Single().Id).IsEqualTo(id);
    await _assertSelectionAsync(byMember.Single().Selection, "a filter beneath the projection leaves it the query's result");
    await Assert.That(byNestedKey.Single().Id).IsEqualTo(id).Because("a key of a dictionary two levels down is a containment test");
    await Assert.That(byMemberUnderAKey.Single().Id).IsEqualTo(id).Because("a member under a dictionary key is too");
    await Assert.That(none).IsEmpty();
    await Assert.That(rows.Where(r => r.Data.Selection.Fixed!.Artwork["front"] == _artwork).ToQueryString()).Contains(" @> ");
  }

  [Test]
  public async Task AFilterASortAndAGrouping_WrittenOverTheProjectedModel_ReachThePromotedColumnsAsync() {
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    await _writeAsync(first, new SplitShapeMixed { Id = first, Note = "doc" }, new() {
      ["status"] = "open",
      ["totals"] = new Dictionary<string, int> { ["tax"] = 2 },
      ["priority"] = 5,
      ["labels"] = null,
    });
    await _writeAsync(second, new SplitShapeMixed { Id = second, Note = "doc" }, new() {
      ["status"] = "open",
      ["totals"] = new Dictionary<string, int> { ["tax"] = 3 },
      ["priority"] = 1,
      ["labels"] = null,
    });
    await using var context = _context();
    var rows = _rows<SplitShapeMixed>(context);

    var filtered = await rows.Select(r => r.Data).Where(m => m.Totals["tax"] == 2).ToListAsync();
    var sorted = await rows.Select(r => r.Data).OrderBy(m => m.Priority).ToListAsync();
    var grouped = await rows.Select(r => r.Data).GroupBy(m => m.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();

    await Assert.That(filtered.Single().Id).IsEqualTo(first);
    await Assert.That(filtered.Single().Totals["tax"]).IsEqualTo(2).Because("the filter moves beneath the projection, which is still copied");
    await Assert.That(sorted.Select(m => m.Id)).IsEquivalentTo(new[] { second, first }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(sorted[0].Totals["tax"]).IsEqualTo(3);
    await Assert.That(grouped.Single().Key).IsEqualTo("open");
    await Assert.That(grouped.Single().Count).IsEqualTo(2);
  }

  [Test]
  public async Task TheReportedShape_ThePromotedColumnProjectedAlone_OrInAnAnonymousObject_IsReadAsync() {
    var id = await _writeCatalogAsync();
    await using var context = _context();
    var rows = _rows<SplitCatalogView>(context).Where(r => r.Id == id);

    var alone = await rows.Select(r => r.Data.Selection).SingleAsync();
    var anonymous = await rows.Select(r => new { r.Id, r.Data.Selection, r.Data.Name }).SingleAsync();
    var count = await rows.Select(r => r.Data).CountAsync();
    var any = await rows.Select(r => r.Data).AnyAsync();

    await _assertSelectionAsync(alone, "the column projected alone");
    await _assertSelectionAsync(anonymous.Selection, "the column in an anonymous projection");
    await Assert.That(anonymous.Name).IsEqualTo("chair");
    await Assert.That(count).IsEqualTo(1).Because("an aggregate over the projection is left as it was");
    await Assert.That(any).IsTrue();
  }

  [Test]
  public async Task AnExtractedModel_WithAPromotedDictionary_IsReadEveryWay_FromItsDocumentAsync() {
    var labels = new Dictionary<string, SplitLabel> { ["a"] = new("x", "y") };
    var id = await _writeAsync(new ExtractedShapeMap { ByKey = labels, Priority = 3, Note = "doc" },
      new() { ["by_key"] = labels, ["priority"] = 3 });

    foreach (var (way, model) in await _readEveryWayAsync<ExtractedShapeMap>(id)) {
      await Assert.That(model.ByKey["a"]).IsEqualTo(new SplitLabel("x", "y")).Because(way);
      await Assert.That(model.Priority).IsEqualTo(3).Because(way);
    }
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ThePromotedDictionaries_UpdatedOnEitherWritePath_AreReadBackAsync(bool atomic) {
    var id = await _writeCatalogAsync(atomic);
    var changed = _selection() with { Narrowed = new() { ["trim"] = new SplitMaterialConstraint { Allowed = ["brass"] } } };
    await using (var context = _context()) {
      var store = new EFCorePostgresPerspectiveStore<SplitCatalogView>(context, _table<SplitCatalogView>(context), UpsertWritePath.Strategy(atomic));
      await store.UpsertWithPhysicalFieldsAsync(id, new SplitCatalogView { Name = "chair", Revision = 5 },
        new Dictionary<string, object?> { ["selection"] = changed });
    }

    foreach (var (way, model) in await _readEveryWayAsync<SplitCatalogView>(id)) {
      await Assert.That(model.Selection.Narrowed!.Keys).IsEquivalentTo(_trim).Because(way);
      await Assert.That(model.Selection.Narrowed["trim"].Allowed).IsEquivalentTo(_brass).Because(way);
      await Assert.That(model.Revision).IsEqualTo(5).Because(way);
    }
  }
}
