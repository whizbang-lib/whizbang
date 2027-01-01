// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Whizbang.Data.EFCore.Postgres.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2629 (V6 of the vector storage plan): what the generators emit for a <c>[VectorField(Shared = true)]</c> field, in
/// both drivers, and that a field without it generates exactly what it generated before the option existed.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
public class SharedVectorFieldGenerationTests {
  private const string TABLE = "wh_per_document";
  private const string VECTORS = "wh_per_document__embedding_vectors";
  private const string VIEW = "wh_per_document__rw";
  private const string STORE = "wh_per_document__store";

  private static string _model(string vectorFieldAttribute, string storage = "[PerspectiveStorage(FieldStorageMode.Split)]") => $$"""
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace MyApp.Perspectives;

    {{storage}}
    public record DocumentModel {
      [StreamId]
      public Guid Id { get; init; }
      {{vectorFieldAttribute}}
      public float[]? Embedding { get; init; }
      public string Title { get; init; } = "";
    }

    public class DocumentPerspective : IPerspectiveFor<DocumentModel, DocumentIndexed> {
      public DocumentModel Apply(DocumentModel currentData, DocumentIndexed @event) => currentData;
    }

    public record DocumentIndexed : IEvent;

    [WhizbangDbContext]
    public class DocumentDbContext : DbContext {
      public DocumentDbContext(DbContextOptions<DocumentDbContext> options) : base(options) { }
    }
    """;

  // ===== Dapper: the schema generator =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ASharedField_WiresTheVectorTable_TheReferenceIndex_AndTheViewAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(1536, Shared = true)]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(sql).IsNotNull();
    await Assert.That(sql).Contains($"wh_share_vector_field('{STORE}', 'embedding', '{VECTORS}', 1536, '{VIEW}', NULL, NULL)");
    await Assert.That(sql).Contains($"CREATE INDEX IF NOT EXISTS ix_{TABLE}_embedding_hash ON {STORE} (\"\"embedding_hash\"\");");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ASharedIndexedField_BuildsItsDeclaredIndexOnTheVectorTable_NotOnTheRowsAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model(
      "[VectorField(1536, Shared = true, IndexType = VectorIndexType.HNSW, DistanceMetric = VectorDistanceMetric.L2)]\n      [Indexed]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(sql).Contains($"'ix_{TABLE}_embedding_vec', 'USING hnsw (vector vector_l2_ops)')");
    await Assert.That(sql).DoesNotContain($"ON {STORE} USING hnsw")
      .Because("the rows hold no vector to index");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ASharedIvfFlatField_PassesItsListsToTheVectorTableIndexAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model(
      "[VectorField(768, Shared = true, IndexLists = 40)]\n      [Indexed]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(sql).Contains("'USING ivfflat (vector vector_cosine_ops) WITH (lists = 40)')");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_AFieldWithoutShared_GeneratesExactlyTodaysSchemaAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(1536)]\n      [Indexed]"));
    var explicitlyOff = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(1536, Shared = false)]\n      [Indexed]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(sql).IsEqualTo(_snapshot("DapperUnsharedVectorSchema.snapshot.txt", sql))
      .Because("an unopted field keeps the schema it had before sharing existed");
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(explicitlyOff, "PerspectiveSchemas.g.sql.cs")).IsEqualTo(sql);
  }

  // ===== EF Core: the schema extension, the model configuration =====

  [Test]
  public async Task EFCore_ASharedField_WiresItInTheSchemaScript_InTheSchemaAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(
      _model("[VectorField(1536, Shared = true)]\n      [Indexed]"));

    var schema = result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();

    await Assert.That(schema).Contains($"SELECT \"\"perspectives\"\".wh_share_vector_field('{STORE}', 'embedding', '{VECTORS}', 1536, '{VIEW}', "
      + "'idx_document_embedding_vec', 'USING ivfflat (vector vector_cosine_ops)');");
    await Assert.That(schema).Contains($"CREATE INDEX IF NOT EXISTS idx_document_embedding_hash ON \"\"perspectives\"\".{STORE} (\"\"embedding_hash\"\")");
    await Assert.That(schema).DoesNotContain($"{STORE} USING ivfflat").Because("the rows hold no vector to index");
  }

  [Test]
  public async Task EFCore_ASharedFieldPastTheIndexableDimensions_IsWiredWithoutAnIndex_AsAnInlineOneWouldBeAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(
      _model("[VectorField(3072, Shared = true)]\n      [Indexed]"));

    var schema = result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();

    await Assert.That(schema).Contains($"wh_share_vector_field('{STORE}', 'embedding', '{VECTORS}', 3072, '{VIEW}', NULL, NULL);")
      .Because("no pgvector index serves more than 2000 dimensions of vector, so none is declared on the vector table");
  }

  [Test]
  public async Task EFCore_AFieldWithoutShared_GeneratesExactlyTodaysSchemaAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(_model("[VectorField(1536)]\n      [Indexed]"));

    var schema = result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();

    // The header names the generator's build version, which differs between a local build and CI; the schema is the rest.
    var tables = string.Join("\n",
      (_section(schema, "string perspectiveTablesSchema = global::System.Text.Encoding.UTF8.GetString(@\"", "\n\"u8);") + "\n" + _section(schema, $"(\"{TABLE}\", global::System.Text.Encoding.UTF8.GetString(@\"", "\"u8)"))
        .Split('\n')
        .Select(line => line.StartsWith("-- Generated: generator v", StringComparison.Ordinal) ? "-- Generated: generator v<version>" : line));

    await Assert.That(tables).IsEqualTo(_snapshot("EFCoreUnsharedVectorSchema.snapshot.txt", tables))
      .Because("an unopted field keeps the schema it had before sharing existed");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCore_ASharedField_MapsTheRowToItsReadView_RecordsItsTable_AndMapsTheReferenceAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(
      _model("[VectorField(1536, Shared = true)]\n      [Indexed]"));

    var configuration = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs");

    await Assert.That(configuration).Contains($"entity.ToTable(\"{VIEW}\", t => t.ExcludeFromMigrations());");
    await Assert.That(configuration).Contains($"entity.HasAnnotation(\"Whizbang:PerspectiveTable\", \"{STORE}\");");
    await Assert.That(configuration).Contains("entity.Property<byte[]?>(\"embedding_hash\")");
    await Assert.That(configuration).DoesNotContain("_embedding_vec\")")
      .Because("the declared index is on the vector table, not the row");
    await Assert.That(configuration).Contains(
      $"global::Whizbang.Data.EFCore.Postgres.SharedVectorModel.Map(modelBuilder, \"{TABLE}__embedding_vectors\", 1536);")
      .Because("a search over the settled field is driven by the vector table, which its vector index serves");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCore_AFieldDeclaredSharedFalse_IsNotSharedAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(_model("[VectorField(1536, Shared = false)]"));

    var configuration = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs");

    await Assert.That(configuration).DoesNotContain("__read").Because("only Shared = true shares the field");
    await Assert.That(configuration).Contains("entity.Property<");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCore_AFieldWithoutShared_MapsNoViewAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(_model("[VectorField(1536)]"));

    var configuration = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs");

    await Assert.That(configuration).DoesNotContain("__read");
    await Assert.That(configuration).DoesNotContain("Whizbang:PerspectiveTable");
    await Assert.That(configuration).DoesNotContain("_hash");
    await Assert.That(configuration).DoesNotContain("SharedVectorModel");
  }

  // ===== The runner: what every writer writes, what a raw reader reads =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Runner_ASharedField_WritesItsReferenceAsANullBesideTheVector_AndRegistersItsVectorTableAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(_model("[VectorField(1536, Shared = true)]"));

    var runner = GeneratorTestHelper.GetGeneratedSource(result, "DocumentPerspectiveRunner.g.cs");

    await Assert.That(runner).Contains("{ \"embedding_hash\", null }")
      .Because("every writer names both columns, so an upsert that meets its row copies the hash its insert computed");
    await Assert.That(runner).Contains("new global::Whizbang.Core.Perspectives.SplitPhysicalColumn(\"embedding\", true) { IsSharedVector = true }");
    await Assert.That(runner).Contains("PerspectivePhysicalFieldRegistry.MarkSharedVector(typeof(global::MyApp.Perspectives.DocumentModel), \"Embedding\");");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Runner_AFieldWithoutShared_WritesNoReferenceAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(_model("[VectorField(1536)]"));

    var runner = GeneratorTestHelper.GetGeneratedSource(result, "DocumentPerspectiveRunner.g.cs");

    await Assert.That(runner).DoesNotContain("embedding_hash");
    await Assert.That(runner).Contains("new global::Whizbang.Core.Perspectives.SplitPhysicalColumn(\"embedding\", true)");
  }

  /// <summary>
  /// The snapshot the generator's output for an unopted field is locked to, captured from the generator before sharing
  /// existed. A missing snapshot fails with the output, so it can be captured.
  /// </summary>
  private static string _snapshot(string name, string? actual) {
    using var stream = typeof(SharedVectorFieldGenerationTests).Assembly.GetManifestResourceStream("Whizbang.Generators.Tests.Snapshots." + name)
      ?? throw new InvalidOperationException($"No snapshot {name}. The output was:\n<<<SNAPSHOT {name}\n{actual}\nSNAPSHOT>>>");
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }

  /// <summary>The text from <paramref name="start"/> through the first <paramref name="end"/> after it.</summary>
  private static string _section(string text, string start, string end) {
    var from = text.IndexOf(start, StringComparison.Ordinal);
    var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
    return text[from..(to + end.Length)];
  }
}
