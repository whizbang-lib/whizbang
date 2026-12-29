// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>The model of the scope round-trip fixture.</summary>
public class ScopeStorageRoundTripModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// The converted scope column (dotnet/efcore#40026, #3297) and the complex-property mapping it replaces store the
/// same document in the same table, in both directions: during a rolling deploy an instance on either mapping reads
/// what the other wrote.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeStorage.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class PerspectiveScopeStorageRoundTripTests : EFCoreTestBase {
  private const string TABLE = "wh_per_scope_storage_round_trip";

  /// <summary>One table, mapped with the scope as a complex property (an earlier release) or as one converted value.</summary>
  private sealed class RoundTripContext(DbContextOptions<RoundTripContext> options, bool converted) : DbContext(options) {
    public bool Converted { get; } = converted;

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<ScopeStorageRoundTripModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        entity.Property(e => e.Version).HasColumnName("version");
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        if (Converted) {
          entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType("jsonb")
            .HasConversion(PerspectiveScopeStorage.Converter());
        } else {
          entity.ComplexProperty(e => e.Scope, s => {
            s.ToJson("scope");
            s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
          });
        }
      });
  }

  /// <summary>A model cache key per mapping, so the two contexts do not share one model.</summary>
  private sealed class MappingCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((RoundTripContext)context).Converted, designTime);
  }

  private RoundTripContext _context(bool converted) {
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
    dataSourceBuilder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    var options = new DbContextOptionsBuilder<RoundTripContext>()
      .UseNpgsql(dataSourceBuilder.Build(), npgsql => npgsql.UseWhizbangFunctions())
      .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, MappingCacheKeyFactory>()
      .Options;
    return new RoundTripContext(options, converted);
  }

  private static PerspectiveScope _populatedScope() => new() {
    TenantId = "tenant-a",
    UserId = "user-a",
    OrganizationId = "org-a",
    AllowedPrincipals = ["user:user-a", "group:group-a"],
    IsSystem = true,
    Extensions = [new ScopeExtension("region", "region-a"), new ScopeExtension("empty", null)],
  };

  private static PerspectiveRow<ScopeStorageRoundTripModel> _row(Guid id, PerspectiveScope scope) => new() {
    Id = id,
    Data = new ScopeStorageRoundTripModel { Name = "row" },
    Metadata = new PerspectiveMetadata { EventType = "event-a" },
    Scope = scope,
    CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    Version = 1,
  };

  private async Task _createTableAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"CREATE TABLE {TABLE} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, " +
      "scope jsonb NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version int NOT NULL)";
    await command.ExecuteNonQueryAsync();
  }

  private async Task<Guid> _writeAsync(bool converted, PerspectiveScope scope) {
    Guid id = TrackedGuid.New();
    await using var context = _context(converted);
    context.Add(_row(id, scope));
    await context.SaveChangesAsync();
    return id;
  }

  private async Task<PerspectiveScope> _readAsync(bool converted, Guid id) {
    await using var context = _context(converted);
    var row = await context.Set<PerspectiveRow<ScopeStorageRoundTripModel>>().AsNoTracking().SingleAsync(r => r.Id == id);
    return row.Scope;
  }

  private async Task<bool> _storedScopesEqualAsync(Guid first, Guid second) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"SELECT (SELECT scope FROM {TABLE} WHERE id = @a) = (SELECT scope FROM {TABLE} WHERE id = @b)";
    command.Parameters.AddWithValue("a", first);
    command.Parameters.AddWithValue("b", second);
    return (bool)(await command.ExecuteScalarAsync())!;
  }

  private static async Task _assertPopulatedAsync(PerspectiveScope read) {
    await Assert.That(read.TenantId).IsEqualTo("tenant-a");
    await Assert.That(read.UserId).IsEqualTo("user-a");
    await Assert.That(read.OrganizationId).IsEqualTo("org-a");
    await Assert.That(read.CustomerId).IsNull();
    await Assert.That(read.AllowedPrincipals).IsEquivalentTo(["user:user-a", "group:group-a"]);
    await Assert.That(read.IsSystem).IsTrue();
    await Assert.That(read.IsDeclaredUnscoped).IsFalse();
    await Assert.That(read.Extensions.Select(e => (e.Key, e.Value)))
      .IsEquivalentTo([("region", (string?)"region-a"), ("empty", (string?)null)]);
  }

  /// <summary>The same scope is stored as the same jsonb document by either mapping, populated or empty.</summary>
  [Test]
  public async Task BothMappings_StoreTheSameDocumentAsync() {
    await _createTableAsync();

    var complexPopulated = await _writeAsync(converted: false, _populatedScope());
    var convertedPopulated = await _writeAsync(converted: true, _populatedScope());
    var complexEmpty = await _writeAsync(converted: false, new PerspectiveScope());
    var convertedEmpty = await _writeAsync(converted: true, new PerspectiveScope());

    await Assert.That(await _storedScopesEqualAsync(complexPopulated, convertedPopulated)).IsTrue();
    await Assert.That(await _storedScopesEqualAsync(complexEmpty, convertedEmpty)).IsTrue();
  }

  /// <summary>A row an instance on the complex mapping wrote reads correctly through the converter.</summary>
  [Test]
  public async Task ARowTheComplexMappingWrote_ReadsThroughTheConverterAsync() {
    await _createTableAsync();
    var id = await _writeAsync(converted: false, _populatedScope());

    await _assertPopulatedAsync(await _readAsync(converted: true, id));
  }

  /// <summary>A row the converter wrote reads correctly on an instance still on the complex mapping.</summary>
  [Test]
  public async Task ARowTheConverterWrote_ReadsThroughTheComplexMappingAsync() {
    await _createTableAsync();
    var id = await _writeAsync(converted: true, _populatedScope());

    await _assertPopulatedAsync(await _readAsync(converted: false, id));
  }
}
