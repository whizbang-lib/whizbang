// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2670: a promoted field whose column name is a PostgreSQL reserved word (<c>only</c>, <c>order</c>,
/// <c>table</c>) must still produce a valid schema. Every statement shape either driver's schema generator writes
/// a column into is checked here: the column definition, the additive <c>ADD COLUMN</c> for a table that already
/// exists, the plain, vector, trigram, search, containment and composite indexes, the length and size checks, the
/// storage options, the backfill and the shared vector's reference column and its index.
/// </summary>
/// <remarks>
/// The generated SQL is embedded in a C# verbatim string, so each double quote of a quoted identifier appears
/// doubled in the generated source: <c>"only"</c> reads <c>""only""</c> there.
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields#column-names</docs>
public class ReservedWordColumnGenerationTests {
  private const string MODEL = """
    using System;
    using System.Collections.Generic;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record KeywordNoted : IEvent;

    [PerspectiveIndex("Order", "Only")]
    public record KeywordModel {
      [StreamId]
      public Guid Id { get; init; }

      [PhysicalField]
      public string? Only { get; init; }

      [PhysicalField]
      [Indexed]
      public int Order { get; init; }

      [PhysicalField(Unique = true)]
      public string? User { get; init; }

      [VectorField(3)]
      [Indexed]
      public float[]? Table { get; init; }

      [PhysicalField(MaxLength = 20)]
      public string? Default { get; init; }

      [PhysicalField(Storage = ColumnStorage.External, Compression = ColumnCompression.Lz4, MaxBytes = 4096)]
      public string? Check { get; init; }

      [PhysicalField]
      [Indexed(IndexKinds.Substring)]
      public string? Group { get; init; }

      [PhysicalField]
      [Indexed(IndexKinds.Search)]
      public string? Limit { get; init; }

      [PhysicalField]
      [Indexed(IndexKinds.Containment)]
      public Dictionary<string, int>? Select { get; init; }

      [PhysicalField(ColumnName = "Having")]
      public string? Clause { get; init; }
    }

    public class KeywordPerspective : IPerspectiveFor<KeywordModel, KeywordNoted> {
      public KeywordModel Apply(KeywordModel currentData, KeywordNoted @event) => currentData;
    }

    [PerspectiveStorage(FieldStorageMode.Split)]
    public record SharedKeywordModel {
      [StreamId]
      public Guid Id { get; init; }

      [VectorField(3, Shared = true)]
      public float[]? Where { get; init; }
    }

    public class SharedKeywordPerspective : IPerspectiveFor<SharedKeywordModel, KeywordNoted> {
      public SharedKeywordModel Apply(SharedKeywordModel currentData, KeywordNoted @event) => currentData;
    }

    [WhizbangDbContext]
    public class KeywordDbContext : DbContext {
      public KeywordDbContext(DbContextOptions<KeywordDbContext> options) : base(options) { }
    }
    """;

  private static async Task<string> _efCoreSchemaAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    return result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();
  }

  [RequiresAssemblyFiles()]
  private static string _dapperSchema() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(MODEL);
    return GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs")!;
  }

  // ===== EF Core: the schema extension's scripts =====

  [Test]
  public async Task EFCore_ColumnDefinition_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("\"\"only\"\" TEXT,");
    await Assert.That(schema).DoesNotContain(" only TEXT,").Because("a bare reserved word is a syntax error in a column list");
  }

  [Test]
  public async Task EFCore_AddColumnOnAnExistingTable_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("ADD COLUMN IF NOT EXISTS \"\"only\"\" TEXT;");
    await Assert.That(schema).Contains("ADD COLUMN IF NOT EXISTS \"\"order\"\" INTEGER;");
  }

  [Test]
  public async Task EFCore_PlainIndex_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("CREATE INDEX IF NOT EXISTS idx_keyword_order ON \"\"testapp\"\".wh_per_keyword__store (\"\"order\"\")");
  }

  [Test]
  public async Task EFCore_VectorIndex_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("USING ivfflat (\"\"table\"\" vector_cosine_ops)");
  }

  [Test]
  public async Task EFCore_LengthCheck_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("CHECK (length(\"\"default\"\") <= 20) NOT VALID;");
  }

  [Test]
  public async Task EFCore_StorageOptions_QuoteAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("ALTER COLUMN \"\"check\"\" SET STORAGE EXTERNAL;");
    await Assert.That(schema).Contains("ALTER COLUMN \"\"check\"\" SET COMPRESSION lz4;");
    await Assert.That(schema).Contains("CHECK (pg_column_size(\"\"check\"\") <= 4096)");
  }

  [Test]
  public async Task EFCore_TrigramAndSearchIndexes_QuoteAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("USING gin (\"\"group\"\" gin_trgm_ops)");
    await Assert.That(schema).Contains("wh_fold(\"\"limit\"\") gin_trgm_ops)");
  }

  [Test]
  public async Task EFCore_ContainmentIndex_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("USING gin (\"\"select\"\" jsonb_path_ops)");
  }

  [Test]
  public async Task EFCore_CompositeIndex_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("(\"\"order\"\", \"\"only\"\")");
  }

  [Test]
  public async Task EFCore_Backfill_QuotesAReservedWordColumnAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("SET \"\"only\"\" = (data ->> 'Only') WHERE \"\"only\"\" IS NULL");
  }

  [Test]
  public async Task EFCore_SharedVector_QuotesItsReferenceColumnAndIndexAsync() {
    var schema = await _efCoreSchemaAsync();

    await Assert.That(schema).Contains("\"\"where\"\" vector(3),").And.Contains("\"\"where_hash\"\" BYTEA");
    await Assert.That(schema).Contains("ON \"\"testapp\"\".wh_per_shared_keyword__store (\"\"where_hash\"\")");
  }

  // ===== Dapper: the schema generator =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ColumnDefinition_QuotesAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("\"\"only\"\" TEXT,");
    await Assert.That(sql).DoesNotContain(" only TEXT,");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_AddColumnOnAnExistingTable_QuotesAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("ALTER TABLE IF EXISTS wh_per_keyword__store ADD COLUMN IF NOT EXISTS \"\"only\"\" TEXT;");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_PlainAndUniqueIndexes_QuoteAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS ix_wh_per_keyword_order ON wh_per_keyword__store(\"\"order\"\");");
    // #3063: one live record per value; a deleted record keeps its value without holding it. The full unique index an
    // earlier release built is dropped once the partial one stands beside it.
    await Assert.That(sql).Contains(
      "CREATE UNIQUE INDEX IF NOT EXISTS ix_wh_per_keyword_user_live ON wh_per_keyword__store(\"\"user\"\") WHERE deleted_id = '00000000-0000-0000-0000-000000000000';");
    await Assert.That(sql).Contains("DROP INDEX IF EXISTS ix_wh_per_keyword_user;");
    await Assert.That(sql.IndexOf("DROP INDEX IF EXISTS ix_wh_per_keyword_user;", StringComparison.Ordinal))
      .IsGreaterThan(sql.IndexOf("ix_wh_per_keyword_user_live", StringComparison.Ordinal))
      .Because("the value stays unique among live records throughout: the partial index exists before the full one goes");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_VectorIndex_QuotesAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("USING ivfflat (\"\"table\"\" vector_cosine_ops)");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_LengthCheck_QuotesAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("CHECK (length(\"\"default\"\") <= 20) NOT VALID;");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_ContainmentIndex_QuotesAReservedWordColumnAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("USING gin (\"\"select\"\" jsonb_path_ops)");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Dapper_SharedVector_QuotesItsReferenceColumnAndIndexAsync() {
    var sql = _dapperSchema();

    await Assert.That(sql).Contains("\"\"where\"\" vector(3),").And.Contains("\"\"where_hash\"\" BYTEA");
    await Assert.That(sql).Contains("ON wh_per_shared_keyword__store (\"\"where_hash\"\");");
  }

  // ===== A declared mixed-case name: folded, as the bare name always was =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ADeclaredMixedCaseColumnName_IsFoldedAsTheBareNameWas_OnBothDriversAsync() {
    var efCore = await _efCoreSchemaAsync();
    var dapper = _dapperSchema();

    await Assert.That(efCore).Contains("ADD COLUMN IF NOT EXISTS \"\"having\"\" TEXT;");
    await Assert.That(efCore).DoesNotContain("\"\"Having\"\"")
      .Because("an earlier release created the column bare, which PostgreSQL folded to having; quoting the declared "
        + "case would add a second, empty column");
    await Assert.That(dapper).Contains("ADD COLUMN IF NOT EXISTS \"\"having\"\" TEXT;");
    await Assert.That(dapper).DoesNotContain("\"\"Having\"\"");
  }
}
