// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Tests for EFCorePostgresLensQuery implementation of ILensQuery.
/// These tests use EF Core InMemory provider for fast, isolated testing.
/// </summary>
[Category("Shard4")]
public class EFCorePostgresLensQueryTests {
  private readonly Uuid7IdProvider _idProvider = new();

  private TestDbContext CreateInMemoryDbContext() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<TestDbContext>()
        .UseInMemoryDatabase(databaseName: _idProvider.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;

    return new TestDbContext(options);
  }

  private async Task SeedPerspectiveAsync(
      TestDbContext context,
      Guid id,
      TestModel data,
      PerspectiveMetadata? metadata = null,
      PerspectiveScope? scope = null) {

    // Create fresh instances to avoid EF Core owned type tracking issues
    var metadataInstance = metadata != null
        ? new PerspectiveMetadata {
          EventType = metadata.EventType,
          EventId = metadata.EventId,
          Timestamp = metadata.Timestamp,
          CorrelationId = metadata.CorrelationId,
          CausationId = metadata.CausationId
        }
        : new PerspectiveMetadata {
          EventType = "TestEvent",
          EventId = Guid.NewGuid().ToString(),
          Timestamp = DateTime.UtcNow
        };

    var scopeInstance = scope != null
        ? new PerspectiveScope {
          TenantId = scope.TenantId,
          CustomerId = scope.CustomerId,
          UserId = scope.UserId,
          OrganizationId = scope.OrganizationId
        }
        : new PerspectiveScope();

    var row = new PerspectiveRow<TestModel> {
      Id = id,
      Data = data,
      Metadata = metadataInstance,
      Scope = scopeInstance,
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      Version = 1
    };

    context.Set<PerspectiveRow<TestModel>>().Add(row);
    await context.SaveChangesAsync();
  }

  // E2-4d d-3: logical-expiry lens filter. A TtlRow perspective hides rows whose expires_at has passed.
  private async Task SeedTtlRowAsync(TestDbContext context, Guid id, DateTime? expiresAt) {
    var row = new PerspectiveRow<TtlRowStoreModel> {
      Id = id,
      Data = new TtlRowStoreModel { Name = "chat" },
      Metadata = new PerspectiveMetadata { EventType = "e", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      Scope = new PerspectiveScope(),
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      Version = 1
    };
    context.Set<PerspectiveRow<TtlRowStoreModel>>().Add(row);
    context.Entry(row).Property("expires_at").CurrentValue = expiresAt;
    await context.SaveChangesAsync();
  }

  [Test]
  public async Task Query_TtlRowPerspective_HidesExpiredRows_KeepsUnexpiredAndNullAsync() {
    var context = CreateInMemoryDbContext();
    PerspectiveTtlRegistry.Register(typeof(TtlRowStoreModel), 3600);

    var expiredId = _idProvider.NewGuid();
    var futureId = _idProvider.NewGuid();
    var nullId = _idProvider.NewGuid();
    await SeedTtlRowAsync(context, expiredId, DateTime.UtcNow.AddMinutes(-5));   // logically expired → hidden
    await SeedTtlRowAsync(context, futureId, DateTime.UtcNow.AddHours(1));       // not yet expired → visible
    await SeedTtlRowAsync(context, nullId, null);                               // never expires → visible

    var lens = new EFCorePostgresLensQuery<TtlRowStoreModel>(context, "ttl_row_perspective");
    var ids = await lens.Query.Select(r => r.Id).ToListAsync();

    await Assert.That(ids).Contains(futureId).Because("A row whose expiry is still in the future is visible to lens reads.");
    await Assert.That(ids).Contains(nullId).Because("A row with no expiry (never expires) is always visible.");
    await Assert.That(ids).DoesNotContain(expiredId).Because("A logically-expired TtlRow row is hidden from lens reads (physical reap is separate).");
  }

  [Test]
  public async Task GetByIdAsync_WhenModelExists_ReturnsModelAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");
    var testId = _idProvider.NewGuid();

    var testModel = new TestModel { Name = "Test", Value = 123 };
    await SeedPerspectiveAsync(context, testId, testModel);

    // Act
    var result = await lensQuery.GetByIdAsync(testId);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("Test");
    await Assert.That(result.Value).IsEqualTo(123);
  }

  [Test]
  public async Task GetByIdAsync_WhenModelDoesNotExist_ReturnsNullAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    // Act
    var result = await lensQuery.GetByIdAsync(_idProvider.NewGuid());

    // Assert
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task Query_ReturnsIQueryable_WithCorrectTypeAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    // Act
    var query = lensQuery.Query;

    // Assert
    await Assert.That(query).IsNotNull();
    await Assert.That(query is not null).IsTrue();
  }

  [Test]
  public async Task Query_CanFilterByDataFields_ReturnsMatchingRowsAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Alice", Value = 100 });
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Bob", Value = 200 });
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Charlie", Value = 100 });

    // Act - Filter by data field
    var results = await lensQuery.Query
        .Where(row => row.Data.Value == 100)
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(2);
    await Assert.That(results.Select(r => r.Data.Name)).Contains("Alice");
    await Assert.That(results.Select(r => r.Data.Name)).Contains("Charlie");
  }

  [Test]
  public async Task Query_CanFilterByMetadataFields_ReturnsMatchingRowsAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    var metadata1 = new PerspectiveMetadata {
      EventType = "OrderCreated",
      EventId = "evt-1",
      Timestamp = DateTime.UtcNow
    };

    var metadata2 = new PerspectiveMetadata {
      EventType = "OrderUpdated",
      EventId = "evt-2",
      Timestamp = DateTime.UtcNow
    };

    var id1 = _idProvider.NewGuid();
    var id2 = _idProvider.NewGuid();
    var id3 = _idProvider.NewGuid();

    await SeedPerspectiveAsync(context, id1, new TestModel { Name = "Test1", Value = 1 }, metadata1);
    await SeedPerspectiveAsync(context, id2, new TestModel { Name = "Test2", Value = 2 }, metadata2);
    await SeedPerspectiveAsync(context, id3, new TestModel { Name = "Test3", Value = 3 }, metadata1);

    // Act - Filter by metadata field
    var results = await lensQuery.Query
        .Where(row => row.Metadata.EventType == "OrderCreated")
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(2);
    await Assert.That(results.Select(r => r.Id)).Contains(id1);
    await Assert.That(results.Select(r => r.Id)).Contains(id3);
  }

  [Test]
  public async Task Query_CanFilterByScopeFields_ReturnsMatchingRowsAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    var scope1 = new PerspectiveScope { TenantId = "tenant-1", UserId = "user-1" };
    var scope2 = new PerspectiveScope { TenantId = "tenant-2", UserId = "user-2" };

    var id1 = _idProvider.NewGuid();
    var id2 = _idProvider.NewGuid();
    var id3 = _idProvider.NewGuid();

    await SeedPerspectiveAsync(context, id1, new TestModel { Name = "Test1", Value = 1 }, scope: scope1);
    await SeedPerspectiveAsync(context, id2, new TestModel { Name = "Test2", Value = 2 }, scope: scope2);
    await SeedPerspectiveAsync(context, id3, new TestModel { Name = "Test3", Value = 3 }, scope: scope1);

    // Act - Filter by scope field
    var results = await lensQuery.Query
        .Where(row => row.Scope.TenantId == "tenant-1")
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(2);
    await Assert.That(results.Select(r => r.Id)).Contains(id1);
    await Assert.That(results.Select(r => r.Id)).Contains(id3);
  }

  [Test]
  public async Task Query_CanProjectAcrossColumns_ReturnsAnonymousTypeAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    var metadata = new PerspectiveMetadata {
      EventType = "OrderCreated",
      EventId = "evt-1",
      Timestamp = DateTime.UtcNow
    };

    var scope = new PerspectiveScope { TenantId = "tenant-1" };

    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Alice", Value = 100 }, metadata, scope);

    // Act - Project fields from data, metadata, and scope
    var results = await lensQuery.Query
        .Select(row => new {
          row.Data.Name,
          row.Metadata.EventType,
          row.Scope.TenantId
        })
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(1);
    await Assert.That(results[0].Name).IsEqualTo("Alice");
    await Assert.That(results[0].EventType).IsEqualTo("OrderCreated");
    await Assert.That(results[0].TenantId).IsEqualTo("tenant-1");
  }

  [Test]
  public async Task Query_SupportsCombinedFilters_FromAllColumnsAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    var metadata1 = new PerspectiveMetadata { EventType = "OrderCreated", EventId = "evt-1", Timestamp = DateTime.UtcNow };
    var metadata2 = new PerspectiveMetadata { EventType = "OrderUpdated", EventId = "evt-2", Timestamp = DateTime.UtcNow };
    var scope1 = new PerspectiveScope { TenantId = "tenant-1" };
    var scope2 = new PerspectiveScope { TenantId = "tenant-2" };

    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Alice", Value = 100 }, metadata1, scope1);
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Bob", Value = 200 }, metadata2, scope1);
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Charlie", Value = 100 }, metadata1, scope2);

    // Act - Filter by data + metadata + scope in single query
    var results = await lensQuery.Query
        .Where(row =>
            row.Data.Value == 100 &&
            row.Metadata.EventType == "OrderCreated" &&
            row.Scope.TenantId == "tenant-1")
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(1);
    await Assert.That(results[0].Data.Name).IsEqualTo("Alice");
  }

  [Test]
  public async Task Query_SupportsComplexLinqOperations_WithOrderByAndSkipTakeAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");

    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Alice", Value = 300 });
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Bob", Value = 100 });
    await SeedPerspectiveAsync(context, _idProvider.NewGuid(), new TestModel { Name = "Charlie", Value = 200 });

    // Act - Complex LINQ with OrderBy, Skip, Take
    var results = await lensQuery.Query
        .OrderBy(row => row.Data.Value)
        .Skip(1)
        .Take(1)
        .ToListAsync();

    // Assert
    await Assert.That(results).Count().IsEqualTo(1);
    await Assert.That(results[0].Data.Name).IsEqualTo("Charlie");
    await Assert.That(results[0].Data.Value).IsEqualTo(200);
  }

  [Test]
  public async Task Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync() {
    // Act & Assert
    var exception = await Assert.That(() =>
        new EFCorePostgresLensQuery<TestModel>(null!, "test_perspective")
    ).ThrowsException();

    await Assert.That(exception).IsTypeOf<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_WithNullTableName_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();

    // Act & Assert
    var exception = await Assert.That(() =>
        new EFCorePostgresLensQuery<TestModel>(context, null!)
    ).ThrowsException();

    await Assert.That(exception).IsTypeOf<ArgumentNullException>();
  }

  /// <summary>
  /// TDD RED Test: Verify that Query property uses AsNoTracking.
  /// This test ensures readonly CQRS queries don't track entities.
  /// </summary>
  [Test]
  public async Task Query_UsesNoTracking_DoesNotTrackEntitiesAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");
    var testId = _idProvider.NewGuid();

    await SeedPerspectiveAsync(context, testId, new TestModel { Name = "Test", Value = 123 });

    // Clear Change Tracker to simulate fresh query context
    context.ChangeTracker.Clear();

    // Act
    var row = await lensQuery.Query.FirstOrDefaultAsync(r => r.Id == testId);

    // Assert - Entity should not be tracked
    var trackedEntries = context.ChangeTracker.Entries<PerspectiveRow<TestModel>>().ToList();
    await Assert.That(trackedEntries).IsEmpty()
        .Because("Query should use AsNoTracking() for readonly CQRS operations");
    await Assert.That(row).IsNotNull()
        .Because("Query should still return the entity data");
  }

  /// <summary>
  /// TDD RED Test: Verify that GetByIdAsync uses AsNoTracking.
  /// This test ensures readonly CQRS queries don't track entities.
  /// </summary>
  [Test]
  public async Task GetByIdAsync_UsesNoTracking_DoesNotTrackEntityAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var lensQuery = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective");
    var testId = _idProvider.NewGuid();

    await SeedPerspectiveAsync(context, testId, new TestModel { Name = "Test", Value = 123 });

    // Clear Change Tracker to simulate fresh query context
    context.ChangeTracker.Clear();

    // Act
    var model = await lensQuery.GetByIdAsync(testId);

    // Assert - Entity should not be tracked
    var trackedEntries = context.ChangeTracker.Entries<PerspectiveRow<TestModel>>().ToList();
    await Assert.That(trackedEntries).IsEmpty()
        .Because("GetByIdAsync should use AsNoTracking() for readonly CQRS operations");
    await Assert.That(model).IsNotNull()
        .Because("GetByIdAsync should still return the model data");
  }
}

/// <summary>
/// Test model for lens query tests.
/// </summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public class TestModel {
  public required string Name { get; init; }
  public required int Value { get; init; }
}

/// <summary>
/// Test DbContext for EF Core InMemory testing.
/// Note: Uses owned types instead of JSON for InMemory compatibility.
/// The actual PostgreSQL implementation will use JSON columns.
/// </summary>
public class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options) {
  protected override void OnModelCreating(ModelBuilder modelBuilder) {
    // Configure PerspectiveRow<TestModel> as entity
    ConfigurePerspectiveRow<TestModel>(modelBuilder);

    // Configure PerspectiveRow<StoreTestModel> as entity (for store tests)
    ConfigurePerspectiveRow<StoreTestModel>(modelBuilder);

    // Configure PerspectiveRow<SoftDeletableModel> as entity (for soft delete tests)
    ConfigurePerspectiveRow<SoftDeletableModel>(modelBuilder);

    // Configure PerspectiveRow<TtlRowStoreModel> (E2-4d TtlRow upsert-stamp tests). Dedicated model so a
    // process-wide PerspectiveTtlRegistry registration can't leak an expires_at onto other tests' rows.
    ConfigurePerspectiveRow<TtlRowStoreModel>(modelBuilder);
  }

  private static void ConfigurePerspectiveRow<TModel>(ModelBuilder modelBuilder)
      where TModel : class {
    modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
      entity.HasKey(e => e.Id);

      // Use owned types for InMemory provider (InMemory doesn't support JSON queries)
      // The actual PostgreSQL implementation will use .ToJson() instead
      entity.OwnsOne(e => e.Data, data => data.WithOwner());

      entity.OwnsOne(e => e.Metadata, metadata => {
        metadata.WithOwner();
        metadata.Property(m => m.EventType).IsRequired();
        metadata.Property(m => m.EventId).IsRequired();
        metadata.Property(m => m.Timestamp).IsRequired();
      });

      // Use JSON conversion for Scope to support complex types like AllowedPrincipals
      // This matches production PostgreSQL JSONB behavior
      entity.Property(e => e.Scope)
          .HasConversion(
              v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
              v => JsonSerializer.Deserialize<PerspectiveScope>(v, JsonSerializerOptions.Default)!);

      // E2-4d: the expires_at shadow property (mirrors the production config) so the TtlRow upsert-stamp +
      // lens-filter tests can set/read it. Harmless for non-TtlRow models (stays null).
      entity.Property<DateTime?>("expires_at");
    });
  }
}
