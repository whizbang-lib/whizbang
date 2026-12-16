// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>The deepest object of the renamed-object fixture, renamed inside a renamed parent.</summary>
public class RenamedObjectTown {
  public string Name { get; set; } = string.Empty;
}

/// <summary>A nested object whose own key, a scalar's key and a nested object's key are all renamed.</summary>
public class RenamedObjectInner {
  public string City { get; set; } = string.Empty;
  public RenamedObjectTown Town { get; set; } = new();
}

/// <summary>An element of a renamed collection.</summary>
public class RenamedObjectLine {
  public string Sku { get; set; } = string.Empty;
}

/// <summary>A perspective model whose nested objects and collection are stored under declared JSON names.</summary>
[SuppressIndexAdvisory("storage fixture; written and read through Entity Framework only")]
public class RenamedObjectModel {
  public string Title { get; set; } = string.Empty;
  public RenamedObjectInner Inner { get; set; } = new();
  public List<RenamedObjectLine> Lines { get; set; } = [];
}

/// <summary>
/// A nested complex property renamed with <c>HasJsonPropertyName</c> is written, read and queried under the declared
/// name at every level (#3139).
/// </summary>
/// <remarks>
/// <para>
/// Measured on both patch versions before the library pinned <c>Microsoft.EntityFrameworkCore.Relational</c>: 10.0.0
/// wrote <c>{"inr":{"cty":..,"twn":{..}},"lns":[..]}</c> but read and queried <c>Inner</c>, <c>Town</c> and
/// <c>Lines</c>, so a row it had just written read back with its renamed objects empty and a containment query for them
/// matched nothing. 10.0.16 reads and queries the name it writes. The framework's own scope document is one such model
/// (<c>Extensions</c> stored as <c>ex</c>), which is why <c>OrderSchemaEvolutionComplexTypeTests</c> saw the scope's
/// extensions read back as null on 10.0.0.
/// </para>
/// <para>
/// Every test here fails on 10.0.0 except the write, which pins that a row written before the pin already holds the
/// declared names, so no stored document needs rewriting for the patch change.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
[Category("Integration")]
[Category("Shard2")]
public class RenamedNestedObjectStorageTests {
  private const string TABLE = "wh_per_renamed_object";

  // The row's stamps are not under test: a fixed instant keeps the stored row the same on every run.
  private static readonly DateTime _stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

  private sealed class StorageDbContext(DbContextOptions<StorageDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<RenamedObjectModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(p => p.Inner, i => {
            i.HasJsonPropertyName("inr");
            i.Property(p => p.City).HasJsonPropertyName("cty");
            i.ComplexProperty(p => p.Town, t => t.HasJsonPropertyName("twn"));
          });
          d.ComplexCollection(p => p.Lines, l => l.HasJsonPropertyName("lns"));
        });
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        entity.Property(e => e.Version).HasColumnName("version");
      });
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("renamed_object")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand($"""
      CREATE TABLE {TABLE} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, scope jsonb NOT NULL,
        created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version int NOT NULL)
      """, db);
    await command.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private StorageDbContext _context() =>
    new(new DbContextOptionsBuilder<StorageDbContext>()
      .UseNpgsql(_connectionString)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private async Task<Guid> _writeAsync() {
    await using var context = _context();
    var id = Guid.CreateVersion7();
    context.Add(new PerspectiveRow<RenamedObjectModel> {
      Id = id,
      Data = new RenamedObjectModel {
        Title = "t",
        Inner = new RenamedObjectInner { City = "Springfield", Town = new RenamedObjectTown { Name = "Shelbyville" } },
        Lines = [new RenamedObjectLine { Sku = "a" }],
      },
      Metadata = new PerspectiveMetadata(),
      Scope = new PerspectiveScope(),
      CreatedAt = _stamp,
      UpdatedAt = _stamp,
      Version = 1,
    });
    await context.SaveChangesAsync();
    return id;
  }

  [Test]
  public async Task AWrite_StoresEveryRenamedNestedObjectUnderItsDeclaredNameAsync() {
    var id = await _writeAsync();

    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand($"SELECT data::text FROM {TABLE} WHERE id = $1", db);
    command.Parameters.AddWithValue(id);
    var data = JsonElement.Parse((string)(await command.ExecuteScalarAsync())!);

    await Assert.That(data.GetProperty("inr").GetProperty("cty").GetString()).IsEqualTo("Springfield");
    await Assert.That(data.GetProperty("inr").GetProperty("twn").GetProperty("Name").GetString()).IsEqualTo("Shelbyville");
    await Assert.That(data.GetProperty("lns")[0].GetProperty("Sku").GetString()).IsEqualTo("a");
    foreach (var clrName in new[] { "Inner", "Lines" }) {
      await Assert.That(data.TryGetProperty(clrName, out _)).IsFalse().Because($"{clrName} is stored under its declared name");
    }
  }

  [Test]
  public async Task ARead_ReadsEveryRenamedNestedObjectBackAsync() {
    var id = await _writeAsync();

    await using var context = _context();
    var row = await context.Set<PerspectiveRow<RenamedObjectModel>>().AsNoTracking().SingleAsync(r => r.Id == id);

    await Assert.That(row.Data.Inner.City).IsEqualTo("Springfield")
      .Because("10.0.0 looked for 'Inner' and read the renamed object as empty");
    await Assert.That(row.Data.Inner.Town.Name).IsEqualTo("Shelbyville");
    await Assert.That(row.Data.Lines).Count().IsEqualTo(1).Because("10.0.0 looked for 'Lines' and read null");
    await Assert.That(row.Scope.Extensions).IsNotNull()
      .Because("the framework's scope stores Extensions as 'ex', which 10.0.0 read back as null");
  }

  [Test]
  public async Task AQuery_NamesTheDeclaredKeyAtEveryLevel_AndFindsTheRowAsync() {
    var id = await _writeAsync();
    var town = "Shelbyville";

    await using var context = _context();
    var query = context.Set<PerspectiveRow<RenamedObjectModel>>().AsNoTracking().Where(r => r.Data.Inner.Town.Name == town);

    await Assert.That(query.ToQueryString()).Contains("{inr,twn,Name}", StringComparison.Ordinal)
      .Because("10.0.0 queried {Inner,Town,Name}, which the document it wrote does not hold");
    await Assert.That(await query.Select(r => r.Id).ToListAsync()).IsEquivalentTo([id]);
  }
}
