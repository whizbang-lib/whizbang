// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Whizbang.Data.EFCore.Postgres.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2773: a read model's name is its read contract. Both drivers' generators create the rows' table as
/// <c>&lt;table&gt;__store</c>, name every index, constraint and vector table after the contract (so nothing an earlier
/// release built is rebuilt), define the contract view over the store last, and register the store as the table the
/// framework addresses and the contract beside it.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract</docs>
public class ReadContractGenerationTests {
  private const string CONTRACT = "wh_per_document";
  private const string STORE = "wh_per_document__store";

  private static string _model(string vectorFieldAttribute) => $$"""
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace MyApp.Perspectives;

    public record DocumentModel {
      [StreamId]
      public Guid Id { get; init; }
      {{vectorFieldAttribute}}
      public float[]? Embedding { get; init; }
      [PhysicalField]
      [Indexed]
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

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_TheTableIsItsStore_IndexedUnderTheContractsName_AndTheContractIsDefinedLastAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(3)]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs")!;
    var entry = sql[sql.IndexOf("new global::System.Collections.Generic.KeyValuePair<string, string>(\"DocumentPerspective\"", StringComparison.Ordinal)..];

    await Assert.That(sql).Contains($"CREATE TABLE IF NOT EXISTS {STORE} (");
    await Assert.That(sql).DoesNotContain($"CREATE TABLE IF NOT EXISTS {CONTRACT} (");
    await Assert.That(sql).Contains($"CREATE INDEX IF NOT EXISTS ix_{CONTRACT}_tenant ON {STORE}(");
    await Assert.That(sql).Contains($"CREATE INDEX IF NOT EXISTS ix_{CONTRACT}_title ON {STORE}(");
    await Assert.That(sql).DoesNotContain($" ON {CONTRACT}(").Because("no statement addresses the contract view");
    await Assert.That(entry.TrimEnd()).Contains($"SELECT wh_define_read_contract('{STORE}', '{CONTRACT}', NULL);\n\"u8)),");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_TheRegistryRecordsTheStore_AndTheContractBesideItAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(3)]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs")!;

    await Assert.That(sql).Contains($"\\\"TableName\\\":\\\"{STORE}\\\"");
    await Assert.That(sql).Contains($"\\\"ContractName\\\":\\\"{CONTRACT}\\\"");
    await Assert.That(sql).Contains($"(\"\"{STORE}\"\", \"\"index\"\", \"\"ix_{CONTRACT}_title\"\"".Replace("\"\"", "\""))
      .Because("the managed-object ledger keys each object by the table it is on, under the name an earlier release gave it");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ASharedField_IsWiredOnTheStore_WithTheVectorTableUnderTheContractsName_AndTheAliasAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(_model("[VectorField(3, Shared = true)]"));

    var sql = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs")!;

    await Assert.That(sql).Contains(
      $"wh_share_vector_field('{STORE}', 'embedding', '{CONTRACT}__embedding_vectors', 3, '{CONTRACT}__rw', NULL, NULL)");
    await Assert.That(sql).Contains($"SELECT wh_define_read_contract('{STORE}', '{CONTRACT}', '{CONTRACT}__read');");
    await Assert.That(sql).Contains($"\\\"ReadAlias\\\":\\\"{CONTRACT}__read\\\"");
  }

  [Test]
  public async Task EFCore_TheSchemaCreatesTheStore_AndDefinesTheContractAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(_model("[VectorField(3, Shared = true)]"));

    var schema = result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();

    await Assert.That(schema).Contains($"CREATE TABLE IF NOT EXISTS \"\"perspectives\"\".{STORE} (");
    await Assert.That(schema).DoesNotContain($"CREATE TABLE IF NOT EXISTS \"\"perspectives\"\".{CONTRACT} (");
    await Assert.That(schema).Contains($"CREATE INDEX IF NOT EXISTS idx_document_created_at ON \"\"perspectives\"\".{STORE} (created_at)");
    await Assert.That(schema).Contains(
      $"wh_share_vector_field('{STORE}', 'embedding', '{CONTRACT}__embedding_vectors', 3, '{CONTRACT}__rw', NULL, NULL);");
    await Assert.That(schema).Contains(
      $"SELECT \"\"perspectives\"\".wh_define_read_contract('{STORE}', '{CONTRACT}', '{CONTRACT}__read');");
    await Assert.That(schema).Contains($"\\\"TableName\\\":\\\"{STORE}\\\"");
    await Assert.That(schema).Contains($"\\\"ContractName\\\":\\\"{CONTRACT}\\\"");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCore_ARowIsMappedToItsStore_OutsideMigrationsAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(_model("[VectorField(3)]"));

    var configuration = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs")!;

    await Assert.That(configuration).Contains($"entity.ToTable(\"{STORE}\", t => t.ExcludeFromMigrations());");
    await Assert.That(configuration).DoesNotContain($"ToTable(\"{CONTRACT}\"");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCore_ASharedRow_IsMappedToItsWriteView_OutsideMigrations_RecordingItsStoreAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(_model("[VectorField(3, Shared = true)]"));

    var configuration = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs")!;

    await Assert.That(configuration).Contains($"entity.ToTable(\"{CONTRACT}__rw\", t => t.ExcludeFromMigrations());");
    await Assert.That(configuration).Contains($"entity.HasAnnotation(\"Whizbang:PerspectiveTable\", \"{STORE}\");");
    await Assert.That(configuration).Contains(
      $"global::Whizbang.Data.EFCore.Postgres.SharedVectorModel.Map(modelBuilder, \"{CONTRACT}__embedding_vectors\", 3);");
  }
}
