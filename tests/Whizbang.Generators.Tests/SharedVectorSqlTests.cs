// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Generators.Shared.Models;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2629: the names and statements of a shared vector field, which both drivers' generators emit from one source.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Generators.Shared/Models/SharedVectorSql.cs</code-under-test>
public class SharedVectorSqlTests {
  private static PhysicalFieldInfo _field(
      bool indexed = true, GeneratorVectorIndexType? type = GeneratorVectorIndexType.IVFFlat,
      GeneratorVectorDistanceMetric? metric = GeneratorVectorDistanceMetric.Cosine, int? lists = null, int? dimensions = 3) =>
    new("Embedding", "embedding", "float[]?", indexed, false, null, true, dimensions, metric, type, lists, IsSharedVector: true);

  [Test]
  public async Task Names_FollowTheTableAndColumn_WithinTheIdentifierLimitAsync() {
    var longTable = "wh_per_" + new string('x', 60);

    await Assert.That(SharedVectorSql.HashColumn("embedding")).IsEqualTo("embedding_hash");
    await Assert.That(SharedVectorSql.VectorTable("wh_per_docs", "embedding")).IsEqualTo("wh_per_docs__embedding_vectors");
    await Assert.That(SharedVectorSql.View("wh_per_docs")).IsEqualTo("wh_per_docs__read");
    await Assert.That(SharedVectorSql.VectorTable(longTable, "embedding").Length).IsEqualTo(63);
    await Assert.That(SharedVectorSql.View(longTable).Length).IsEqualTo(63);
  }

  [Test]
  public async Task IndexUsing_NamesTheMethodAndTheMetricsOperatorClass_OnTheVectorColumnAsync() {
    await Assert.That(SharedVectorSql.IndexUsing(_field())).IsEqualTo("USING ivfflat (vector vector_cosine_ops)");
    await Assert.That(SharedVectorSql.IndexUsing(_field(lists: 12))).IsEqualTo("USING ivfflat (vector vector_cosine_ops) WITH (lists = 12)");
    await Assert.That(SharedVectorSql.IndexUsing(_field(type: GeneratorVectorIndexType.HNSW, metric: GeneratorVectorDistanceMetric.L2, lists: 12)))
      .IsEqualTo("USING hnsw (vector vector_l2_ops)").Because("lists is an IVFFlat parameter");
    await Assert.That(SharedVectorSql.IndexUsing(_field(type: GeneratorVectorIndexType.HNSW, metric: GeneratorVectorDistanceMetric.InnerProduct)))
      .IsEqualTo("USING hnsw (vector vector_ip_ops)");
    await Assert.That(SharedVectorSql.IndexUsing(_field(metric: null))).IsEqualTo("USING ivfflat (vector vector_cosine_ops)");
  }

  [Test]
  public async Task IndexUsing_IsNull_WithoutADeclaredIndexOrANameableMethodAsync() {
    await Assert.That(SharedVectorSql.IndexUsing(null!)).IsNull();
    await Assert.That(SharedVectorSql.IndexUsing(_field(indexed: false))).IsNull();
    await Assert.That(SharedVectorSql.IndexUsing(_field(type: GeneratorVectorIndexType.None))).IsNull();
    await Assert.That(SharedVectorSql.IndexUsing(_field(type: (GeneratorVectorIndexType)99))).IsNull();
  }

  [Test]
  public async Task Wire_CallsTheMigrationsFunction_OnTheStore_NamingItsObjectsAfterTheReadModel_WithTheIndexWhenOneIsDeclaredAsync() {
    await Assert.That(SharedVectorSql.Wire("\"svc\".", "wh_per_docs__store", "wh_per_docs", _field(), "idx_docs_embedding_vec")).IsEqualTo(
      "SELECT \"svc\".wh_share_vector_field('wh_per_docs__store', 'embedding', 'wh_per_docs__embedding_vectors', 3, 'wh_per_docs__rw', "
      + "'idx_docs_embedding_vec', 'USING ivfflat (vector vector_cosine_ops)');");
    await Assert.That(SharedVectorSql.Wire("", "wh_per_docs__store", "wh_per_docs", _field(indexed: false, dimensions: null), "unused")).IsEqualTo(
      "SELECT wh_share_vector_field('wh_per_docs__store', 'embedding', 'wh_per_docs__embedding_vectors', 0, 'wh_per_docs__rw', NULL, NULL);");
  }

  [Test]
  public async Task DefineContract_DefinesTheReadModelsViewOverItsStore_WithTheAliasOnlyForASharedFieldAsync() {
    await Assert.That(SharedVectorSql.DefineContract("\"svc\".", "wh_per_docs__store", "wh_per_docs", hasSharedField: true))
      .IsEqualTo("SELECT \"svc\".wh_define_read_contract('wh_per_docs__store', 'wh_per_docs', 'wh_per_docs__read');");
    await Assert.That(SharedVectorSql.DefineContract("", "wh_per_docs__store", "wh_per_docs", hasSharedField: false))
      .IsEqualTo("SELECT wh_define_read_contract('wh_per_docs__store', 'wh_per_docs', NULL);");
  }

  [Test]
  public async Task HashIndex_IndexesTheReferenceColumnAsync() {
    await Assert.That(SharedVectorSql.HashIndex("ix_docs_embedding_hash", "\"svc\".wh_per_docs", "embedding"))
      .IsEqualTo("CREATE INDEX IF NOT EXISTS ix_docs_embedding_hash ON \"svc\".wh_per_docs (\"embedding_hash\");");
  }
}
