// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>A Split read model with a vector field, shared in one table and inline in the other (#2629).</summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public sealed class SharedVectorDocument {
  public float[]? Embedding { get; set; }

  public string Title { get; set; } = "";
}

/// <summary>The same read model, kept inline, to compare a shared field with.</summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public sealed class InlineVectorDocument {
  public float[]? Embedding { get; set; }

  public string Title { get; set; } = "";
}

/// <summary>
/// The shared table's model as a build that no longer declares the field shared maps it (#2631): to the table itself,
/// with no reference column, its column an ordinary vector.
/// </summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public sealed class UnsharedVectorDocument {
  public float[]? Embedding { get; set; }

  public string Title { get; set; } = "";
}

/// <summary>
/// The two tables, mapped as the generators map them (#2629): a vector perspective in a context of its own would join
/// every generated context in this assembly, and every context here would then need pgvector. The shared row is mapped
/// to its read view, with its table recorded and the reference as a shadow property; the schema is the
/// generated table and the call that wires the field; the hydrators and registrations are the ones the runner and the
/// EF Core registration emit. <c>SharedVectorFieldGenerationTests</c> pins the generated side of each.
/// </summary>
public sealed class SharedVectorDbContext : DbContext {
  public SharedVectorDbContext(DbContextOptions<SharedVectorDbContext> options) : base(options) {
    // As every generated context does: a tracked row's promoted columns are copied into its model.
    SplitModeChangeTrackerHydrator.EnsureHooked(this);
  }

  /// <summary>The shared read model's name: its read contract (#2773).</summary>
  public const string SHARED_CONTRACT = "wh_per_shared_vector_document";

  /// <summary>The shared read model's store, the table the framework addresses.</summary>
  public const string SHARED_TABLE = SHARED_CONTRACT + "__store";
  public const string INLINE_TABLE = "wh_per_inline_vector_document";

  protected override void OnModelCreating(ModelBuilder modelBuilder) {
    modelBuilder.HasDefaultSchema("public");
    modelBuilder.Entity<PerspectiveRow<SharedVectorDocument>>(entity => {
      // As the generated configuration maps a row with a shared field: to its write view, its store recorded (#2773).
      entity.ToTable(SHARED_CONTRACT + "__rw", t => t.ExcludeFromMigrations());
      entity.HasAnnotation("Whizbang:PerspectiveTable", SHARED_TABLE);
      _row(entity);
      entity.Property<byte[]?>("embedding_hash").HasColumnName("embedding_hash").HasColumnType("bytea");
      // As the generated configuration maps the field's vector table, which a search over a settled field is driven by.
      SharedVectorModel.Map(modelBuilder, SHARED_CONTRACT + "__embedding_vectors", 3);
    });
    modelBuilder.Entity<PerspectiveRow<InlineVectorDocument>>(entity => {
      entity.ToTable(INLINE_TABLE);
      _row(entity);
    });
    // The build that turned the shared field off maps the same table as an ordinary one.
    modelBuilder.Entity<PerspectiveRow<UnsharedVectorDocument>>(entity => {
      entity.ToTable(SHARED_TABLE);
      _row(entity);
    });
    // As every generated context does: the documents' temporals are stored as numbers.
    Whizbang.Data.EFCore.Postgres.Perspectives.CanonicalTemporalConvention.Apply(modelBuilder);
  }

  private static void _row<TModel>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity)
      where TModel : class {
    entity.HasKey(e => e.Id);
    entity.Property(e => e.Id).HasColumnName("id");
    entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
    entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
    entity.ComplexProperty(e => e.Scope, s => {
      s.ToJson("scope");
      s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
    });
    entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
    entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
    entity.Property(e => e.Version).HasColumnName("version").IsRequired();
    entity.Property<DateTime?>("expires_at").HasColumnName("expires_at");
    entity.Property<Vector?>("embedding").HasColumnName("embedding").HasColumnType("vector(3)");
  }

  /// <summary>Options as the turnkey registration builds them: pgvector and the physical-field interceptors.</summary>
  public static DbContextOptions<SharedVectorDbContext> Options(NpgsqlDataSource dataSource) =>
    new DbContextOptionsBuilder<SharedVectorDbContext>()
      .UseNpgsql(dataSource, o => o.UseVector())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  /// <summary>The generated schema of both tables, and the registrations the generators emit for them.</summary>
  public static async Task InitializeAsync(NpgsqlDataSource dataSource) {
    await using (var command = dataSource.CreateCommand($"""
      CREATE EXTENSION IF NOT EXISTS vector;
      CREATE TABLE {SHARED_TABLE} (
        id UUID NOT NULL PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        expires_at TIMESTAMPTZ, version INTEGER NOT NULL, embedding vector(3),
        embedding_hash BYTEA);
      SELECT wh_share_vector_field('{SHARED_TABLE}', 'embedding', '{SHARED_CONTRACT}__embedding_vectors', 3, '{SHARED_CONTRACT}__rw', NULL, NULL);
      CREATE INDEX IF NOT EXISTS idx_shared_vector_document_embedding_hash ON {SHARED_TABLE} (embedding_hash);
      SELECT wh_define_read_contract('{SHARED_TABLE}', '{SHARED_CONTRACT}', '{SHARED_CONTRACT}__read');
      SELECT wh_close_read_contract_window();
      CREATE TABLE {INLINE_TABLE} (
        id UUID NOT NULL PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        expires_at TIMESTAMPTZ, version INTEGER NOT NULL, embedding vector(3));
      """)) {
      await command.ExecuteNonQueryAsync();
    }
    // The data source loaded its types before the extension existed.
    await using (var connection = await dataSource.OpenConnectionAsync()) {
      await connection.ReloadTypesAsync();
    }
    _register<SharedVectorDocument>(shared: true, (d, v) => d.Embedding = v);
    _register<InlineVectorDocument>(shared: false, (d, v) => d.Embedding = v);
    _register<UnsharedVectorDocument>(shared: false, (d, v) => d.Embedding = v);
  }

  private static void _register<TModel>(bool shared, Action<TModel, float[]?> set) where TModel : class {
    PhysicalFieldRegistry.Register<TModel>("Embedding", "embedding", isVector: true);
    PerspectivePhysicalFieldRegistry.Register(typeof(TModel), "Embedding", "embedding", FieldStorageMode.Split, isVector: true);
    if (shared) {
      PerspectivePhysicalFieldRegistry.MarkSharedVector(typeof(TModel), "Embedding");
    }
    SplitPhysicalFieldRegistry.Register(new SplitPhysicalFieldMap<TModel>(
      [new SplitPhysicalColumn("embedding", true) { IsSharedVector = shared }],
      (model, read) => {
        set(model, read.GetVector("embedding"));
        return model;
      }));
    PhysicalFieldHydratorRegistry.Register<TModel>((data, entity) => {
      var row = (PerspectiveRow<TModel>)entity;
      if (row.Data is not null) {
        set(row.Data, data.GetPropertyValue<Vector?>("embedding")?.ToArray());
      }
    });
    SplitModeChangeTrackerHydrator.Register(typeof(PerspectiveRow<TModel>), entry => {
      var row = (PerspectiveRow<TModel>)entry.Entity;
      set(row.Data, ((Vector?)entry.Property("embedding").CurrentValue)?.ToArray());
      entry.State = EntityState.Detached;
    });
  }
}
