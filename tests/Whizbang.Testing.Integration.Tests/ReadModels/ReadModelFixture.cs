// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Integration.Tests.Generated;

// The context sits in the assembly's root namespace: its generated schema extensions call the association
// extensions the generator emits under <assembly>.Generated.
namespace Whizbang.Testing.Integration.Tests;

/// <summary>A Split read model with a full-width shared vector (#2774), the layout behind #2773.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture; the table holds the rows one test seeds")]
public record LayoutArticle {
  [StreamId]
  public Guid Id { get; init; }

  [VectorField(LayoutArticle.DIMENSIONS, Shared = true)]
  public float[]? Embedding { get; init; }

  public string Title { get; init; } = "";

  /// <summary>The width of the embedding, as a production model's.</summary>
  public const int DIMENSIONS = 3072;
}

/// <summary>A read model with no storage option.</summary>
[SuppressIndexAdvisory("test fixture; the table holds the rows one test seeds")]
public record LayoutNote {
  [StreamId]
  public Guid Id { get; init; }

  public string Text { get; init; } = "";
}

/// <summary>A read model a test never names, to show only the named ones are created.</summary>
[SuppressIndexAdvisory("test fixture; never created")]
public record LayoutUnnamed {
  [StreamId]
  public Guid Id { get; init; }
}

/// <summary>The event the fixture perspectives apply.</summary>
public record LayoutTouched : IEvent {
  [StreamId]
  public Guid Id { get; init; }
}

/// <summary>The perspective over <see cref="LayoutArticle"/>.</summary>
public class LayoutArticlePerspective : IPerspectiveFor<LayoutArticle, LayoutTouched> {
  public LayoutArticle Apply(LayoutArticle currentData, LayoutTouched @event) => currentData;
}

/// <summary>The perspective over <see cref="LayoutNote"/>.</summary>
public class LayoutNotePerspective : IPerspectiveFor<LayoutNote, LayoutTouched> {
  public LayoutNote Apply(LayoutNote currentData, LayoutTouched @event) => currentData;
}

/// <summary>The perspective over <see cref="LayoutUnnamed"/>.</summary>
public class LayoutUnnamedPerspective : IPerspectiveFor<LayoutUnnamed, LayoutTouched> {
  public LayoutUnnamed Apply(LayoutUnnamed currentData, LayoutTouched @event) => currentData;
}

/// <summary>A generated context over the fixture read models, as a consumer declares one.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class LayoutDbContext(DbContextOptions<LayoutDbContext> options) : DbContext(options);

/// <summary>
/// A database per test, copied from a template that holds the framework's own schema, so each test pays for the
/// framework migrations once per run, not once per test.
/// </summary>
internal sealed class LayoutDatabase : IAsyncDisposable {
  private static readonly SemaphoreSlim _templateGate = new(1, 1);
  private static string? _template;

  private LayoutDatabase(PerTestDatabase database, NpgsqlDataSource dataSource) {
    Database = database;
    DataSource = dataSource;
  }

  public PerTestDatabase Database { get; }

  public NpgsqlDataSource DataSource { get; }

  public LayoutDbContext Context() => new(Options(DataSource));

  public static DbContextOptions<LayoutDbContext> Options(NpgsqlDataSource dataSource) =>
    new DbContextOptionsBuilder<LayoutDbContext>()
      .UseNpgsql(dataSource, o => o.UseVector())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  public static async Task<LayoutDatabase> CreateAsync() {
    await SharedPostgresContainer.InitializeOrSkipAsync();
    var template = await _templateAsync();
    var database = await PerTestDatabaseFactory.CreateFromTemplateAsync("layout", template);
    return new LayoutDatabase(database, _dataSource(database.ConnectionString));
  }

  /// <summary>The template: the framework's schema alone, the first step of every schema creation.</summary>
  private static async Task<string> _templateAsync() {
    await _templateGate.WaitAsync();
    try {
      if (_template is not null) {
        return _template;
      }
      var template = await PerTestDatabaseFactory.CreateAsync("layouttpl");
      var builder = new NpgsqlConnectionStringBuilder(template.ConnectionString) { Pooling = false };
      await using (var dataSource = _dataSource(builder.ConnectionString)) {
        await using var context = new LayoutDbContext(Options(dataSource));
        await context.CreateWhizbangReadModelSchemaAsync([]);
      }
      _template = template.Name;
      return _template;
    } finally {
      _templateGate.Release();
    }
  }

  private static NpgsqlDataSource _dataSource(string connectionString) {
    var builder = new NpgsqlDataSourceBuilder(connectionString);
    builder.UseVector();
    return builder.Build();
  }

  public async ValueTask DisposeAsync() {
    await DataSource.DisposeAsync();
    await PerTestDatabaseFactory.DropAsync(Database.Name);
  }
}
