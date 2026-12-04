// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Data.Postgres.Perspectives;
using Whizbang.Generators.Shared.Models;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629: a raw reader of a shared vector field names the vector table the schema generators wired, derived at run time
/// from the live table the reader knows, and reads the vector from wherever it is.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/SharedVectorColumns.cs</code-under-test>
[Category("Shard5")]
public class SharedVectorColumnsTests {
  [Test]
  [Arguments("wh_per_docs", "embedding")]
  [Arguments("wh_per_a_very_long_perspective_table_name_that_pushes_past", "embedding")]
  public async Task TheVectorTable_IsTheGeneratorsAsync(string table, string column) {
    await Assert.That(SharedVectorColumns.VectorTable(table, column)).IsEqualTo(SharedVectorSql.VectorTable(table, column));
  }

  /// <summary>#2799: a store shortened with a digest finds the vector table its read model's name was given.</summary>
  [Test]
  public async Task TheVectorTable_OfAStoreShortenedWithADigest_IsTheOneNamedAfterItsReadModelAsync() {
    var contract = "wh_per_" + new string('v', 50);
    var store = Whizbang.Generators.Shared.Utilities.PerspectiveTableNaming.StoreName(contract);
    Whizbang.Core.Perspectives.PerspectiveStoreNames.Register(contract, store);

    await Assert.That(SharedVectorColumns.VectorTable(store, "embedding")).IsEqualTo(SharedVectorSql.VectorTable(contract, "embedding"));
  }

  [Test]
  public async Task TheSelect_ReadsTheColumn_OrTheVectorItsReferenceNames_AsTheModelsComponentsAsync() {
    await Assert.That(SharedVectorColumns.Select("embedding", "\"svc\".\"wh_per_docs\"")).IsEqualTo(
      "COALESCE(\"embedding\", (SELECT wb_v.vector FROM \"svc\".wh_per_docs__embedding_vectors wb_v WHERE wb_v.vector_hash = \"embedding_hash\"))::real[]");
    await Assert.That(SharedVectorColumns.Select("embedding", "wh_per_docs")).IsEqualTo(
      "COALESCE(\"embedding\", (SELECT wb_v.vector FROM wh_per_docs__embedding_vectors wb_v WHERE wb_v.vector_hash = \"embedding_hash\"))::real[]")
      .Because("a bare table names its vector table bare, resolved where the table is");
  }

  /// <summary>Issue #2670: a vector column named by a reserved word is quoted, as is its reference column.</summary>
  [Test]
  public async Task TheSelect_QuotesAColumnNamedByAReservedWordAsync() {
    await Assert.That(SharedVectorColumns.Select("table", "wh_per_docs")).IsEqualTo(
      "COALESCE(\"table\", (SELECT wb_v.vector FROM wh_per_docs__table_vectors wb_v WHERE wb_v.vector_hash = \"table_hash\"))::real[]");
    await Assert.That(SharedVectorColumns.SelectVector(new Whizbang.Core.Perspectives.SplitPhysicalColumn("table", true), "db", "wh_per_docs"))
      .IsEqualTo("\"table\"::real[]");
  }

  [Test]
  [NotInParallel(SharedVectorStates.KEY)]   // the shared vector field states are process-wide
  public async Task AFrameworkRead_SelectsAVectorFromEitherPlace_WhileItIsSharedOrConvertingOut_AndTheColumnOtherwiseAsync() {
    var store = Whizbang.Core.Perspectives.SharedVectorFields.Store("db", "app");
    Whizbang.Core.Perspectives.SharedVectorFields.Replace(store, [
      new Whizbang.Core.Perspectives.SharedVectorFieldState("wh_per_off", "embedding",
        Whizbang.Core.Perspectives.SharedVectorFieldState.CONVERTING_OUT, "wh_per_off__read", 4)]);
    try {
      var shared = SharedVectorColumns.SelectVector(
        new Whizbang.Core.Perspectives.SplitPhysicalColumn("embedding", true) { IsSharedVector = true }, "db", "wh_per_on");
      var off = SharedVectorColumns.SelectVector(new Whizbang.Core.Perspectives.SplitPhysicalColumn("embedding", true), "db", "\"app\".\"wh_per_off\"");
      var elsewhere = SharedVectorColumns.SelectVector(new Whizbang.Core.Perspectives.SplitPhysicalColumn("embedding", true), "db", "wh_per_off");
      var plain = SharedVectorColumns.SelectVector(new Whizbang.Core.Perspectives.SplitPhysicalColumn("embedding", true), "db", "app.wh_per_plain");

      await Assert.That(shared).IsEqualTo(SharedVectorColumns.Select("embedding", "wh_per_on"));
      await Assert.That(off).IsEqualTo(SharedVectorColumns.Select("embedding", "\"app\".\"wh_per_off\""))
        .Because("the field was turned off and some rows still hold a reference in that store");
      await Assert.That(elsewhere).IsEqualTo("\"embedding\"::real[]").Because("in the public schema the field is not converting");
      await Assert.That(plain).IsEqualTo("\"embedding\"::real[]");
    } finally {
      Whizbang.Core.Perspectives.SharedVectorFields.Replace(store, []);
    }
  }
}
