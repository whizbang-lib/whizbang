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

  [Test]
  public async Task TheSelect_ReadsTheColumn_OrTheVectorItsReferenceNames_AsTheModelsComponentsAsync() {
    await Assert.That(SharedVectorColumns.Select("embedding", "\"svc\".\"wh_per_docs\"")).IsEqualTo(
      "COALESCE(embedding, (SELECT wb_v.vector FROM \"svc\".wh_per_docs__embedding_vectors wb_v WHERE wb_v.vector_hash = embedding_hash))::real[]");
    await Assert.That(SharedVectorColumns.Select("embedding", "wh_per_docs")).IsEqualTo(
      "COALESCE(embedding, (SELECT wb_v.vector FROM wh_per_docs__embedding_vectors wb_v WHERE wb_v.vector_hash = embedding_hash))::real[]")
      .Because("a bare table names its vector table bare, resolved where the table is");
  }
}
