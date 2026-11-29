// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Tests.Utilities;

/// <summary>
/// The registry payload builder both drivers' generators share (#1548).
/// </summary>
/// <code-under-test>src/Whizbang.Generators.Shared/Utilities/PerspectiveRegistryPayload.cs</code-under-test>
public class PerspectiveRegistryPayloadTests {

  private static string _columnType(PhysicalFieldInfo field) => "TEXT";

  [Test]
  public async Task ToJson_NoEntries_IsAnEmptyArrayAsync() {
    await Assert.That(PerspectiveRegistryPayload.ToJson([], "svc", _columnType)).IsEqualTo("[]");
  }

  [Test]
  public async Task ToJson_TwoEntries_SeparatesThemAndEscapesEachNameAsync() {
    var json = PerspectiveRegistryPayload.ToJson([
      new PerspectiveRegistryEntry("A.Outer+Model", "wh_per_a", "A.Perspective", [], false, false),
      new PerspectiveRegistryEntry("B.\"Quoted\"", "wh_per_b", "B.Perspective", [], true, true),
    ], "svc\\name", _columnType);

    await Assert.That(json).StartsWith("[{\"ClrTypeName\":\"A.Outer+Model\"");
    await Assert.That(json).Contains("},{\"ClrTypeName\":\"B.\\\"Quoted\\\"\"");
    await Assert.That(json).Contains("\"ServiceName\":\"svc\\\\name\"");
  }

  [Test]
  public async Task ToJson_WithAFormerTableName_CarriesIt_AndWithoutOne_WritesNoFieldAsync() {
    var json = PerspectiveRegistryPayload.ToJson([
      new PerspectiveRegistryEntry("A.Model", "wh_per_a", "A.APerspective", [], false, false, "wh_per_a_perspective"),
      new PerspectiveRegistryEntry("B.Model", "wh_per_b", "B.BPerspective", [], false, false),
    ], "svc", _columnType);

    await Assert.That(json).Contains("\"PerspectiveName\":\"A.APerspective\",\"FormerTableName\":\"wh_per_a_perspective\"}")
      .Because("the Dapper driver follows a table from the name a released build gave it (#1719)");
    await Assert.That(json).EndsWith("\"PerspectiveName\":\"B.BPerspective\"}]")
      .Because("an entry with no former name carries no field for one");
  }

  [Test]
  public async Task Indexes_FollowTheDocumentIndexDecisionsAsync() {
    var none = PerspectiveRegistryPayload.Indexes(new("M", "wh_per_m", "P", [], false, false)).ConvertAll(i => i.Name);
    var both = PerspectiveRegistryPayload.Indexes(new("M", "wh_per_m", "P", [], true, true)).ConvertAll(i => i.Name);

    await Assert.That(none).IsEquivalentTo(["idx_m_created_at", "idx_m_scope_gin"]);
    await Assert.That(both).Contains("idx_m_data_gin");
    await Assert.That(both).Contains("idx_m_metadata_gin");
  }

  [Test]
  [Arguments(GeneratorVectorIndexType.HNSW, "hnsw")]
  [Arguments(GeneratorVectorIndexType.IVFFlat, "ivfflat")]
  [Arguments(GeneratorVectorIndexType.None, null)]
  [Arguments((GeneratorVectorIndexType)99, null)]
  public async Task Indexes_VectorField_UseTheMethodItNames_OrNoneAsync(GeneratorVectorIndexType indexType, string? method) {
    var field = new PhysicalFieldInfo("Embedding", "embedding", "float[]", IsIndexed: true, IsUnique: false, MaxLength: null,
      IsVector: true, VectorDimensions: 3, VectorDistanceMetric: null, VectorIndexType: indexType, VectorIndexLists: null);

    var vec = PerspectiveRegistryPayload.Indexes(new("M", "wh_per_m", "P", [field], false, false))
      .SingleOrDefault(i => i.Name == "idx_m_embedding_vec");

    await Assert.That(vec?.Type).IsEqualTo(method)
      .Because("the registry describes the index the DDL builds, and the DDL builds none it cannot name");
  }

  [Test]
  public async Task Columns_ASharedVectorField_DescribesItsReferenceColumn_AndAnUnsharedOneDoesNotAsync() {
    var shared = new PhysicalFieldInfo("Embedding", "embedding", "float[]", IsIndexed: true, IsUnique: false, MaxLength: null,
      IsVector: true, VectorDimensions: 3, VectorDistanceMetric: null, VectorIndexType: GeneratorVectorIndexType.HNSW,
      VectorIndexLists: null, IsSharedVector: true);
    var inline = shared with { IsSharedVector = false };

    var sharedColumns = PerspectiveRegistryPayload.Columns(new("M", "wh_per_m", "P", [shared], false, false), _ => "vector(3)");
    var inlineColumns = PerspectiveRegistryPayload.Columns(new("M", "wh_per_m", "P", [inline], false, false), _ => "vector(3)");
    var sharedIndexes = PerspectiveRegistryPayload.Indexes(new("M", "wh_per_m", "P", [shared], false, false));

    await Assert.That(sharedColumns.SingleOrDefault(c => c.Name == "embedding_hash")?.Type).IsEqualTo("bytea")
      .Because("#2631: the registry tells a field that is shared from one that was, which is what turns sharing off");
    await Assert.That(inlineColumns.Any(c => c.Name == "embedding_hash")).IsFalse()
      .Because("an unopted field keeps today's schema and its hash");
    await Assert.That(sharedIndexes.Any(i => i.Name == "idx_m_embedding_vec")).IsFalse()
      .Because("a shared field's vector index is on its vector table, not on the perspective table");
    await Assert.That(sharedIndexes.SingleOrDefault(i => i.Name == "idx_m_embedding_hash")?.Type).IsEqualTo("btree");
  }

  [Test]
  public async Task Indexes_IndexedScalarField_IsABtreeAsync() {
    var field = new PhysicalFieldInfo("Price", "price", "decimal", IsIndexed: true, IsUnique: false, MaxLength: null,
      IsVector: false, VectorDimensions: null, VectorDistanceMetric: null, VectorIndexType: null, VectorIndexLists: null);

    var index = PerspectiveRegistryPayload.Indexes(new("M", "wh_per_m", "P", [field], false, false)).Single(i => i.Name == "idx_m_price");

    await Assert.That(index.Type).IsEqualTo("btree");
  }

  [Test]
  public async Task EscapeJsonString_EscapesControlCharactersAsync() {
    await Assert.That(PerspectiveRegistryPayload.EscapeJsonString("a\nb\rc\td")).IsEqualTo("a\\nb\\rc\\td");
  }
}
