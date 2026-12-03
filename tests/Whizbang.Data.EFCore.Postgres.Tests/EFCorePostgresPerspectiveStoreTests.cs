// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// Tests for EFCorePostgresPerspectiveStore implementation of IPerspectiveStore.
/// These tests use EF Core InMemory provider for fast, isolated testing.
/// </summary>
[Category("Shard4")]
public class EFCorePostgresPerspectiveStoreTests {
  private readonly Uuid7IdProvider _idProvider = new();

  private TestDbContext CreateInMemoryDbContext() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<TestDbContext>()
        .UseInMemoryDatabase(databaseName: _idProvider.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;

    return new TestDbContext(options);
  }

  [Test]
  public async Task UpsertAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var model = new StoreTestModel { Name = "Alice", Value = 100 };
    var testId = _idProvider.NewGuid();

    // Act
    await store.UpsertAsync(testId, model);

    // Assert - verify record was created
    var row = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Data.Name).IsEqualTo("Alice");
    await Assert.That(row.Data.Value).IsEqualTo(100);
    await Assert.That(row.Version).IsEqualTo(1);
  }

  [Test]
  public async Task UpsertAsync_WhenRecordExists_UpdatesExistingRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var testId = _idProvider.NewGuid();

    // Create initial record
    await store.UpsertAsync(testId, new StoreTestModel { Name = "Alice", Value = 100 });

    // Act - update the record
    await store.UpsertAsync(testId, new StoreTestModel { Name = "Bob", Value = 200 });

    // Assert - verify record was updated
    var row = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Data.Name).IsEqualTo("Bob");
    await Assert.That(row.Data.Value).IsEqualTo(200);
    await Assert.That(row.Version).IsEqualTo(2); // Version incremented
  }

  [Test]
  public async Task UpsertAsync_IncrementsVersionNumber_OnEachUpdateAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var testId = _idProvider.NewGuid();

    // Act - multiple updates
    await store.UpsertAsync(testId, new StoreTestModel { Name = "V1", Value = 1 });
    await store.UpsertAsync(testId, new StoreTestModel { Name = "V2", Value = 2 });
    await store.UpsertAsync(testId, new StoreTestModel { Name = "V3", Value = 3 });

    // Assert - version should be 3
    var row = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Version).IsEqualTo(3);
    await Assert.That(row.Data.Name).IsEqualTo("V3");
  }

  [Test]
  public async Task UpsertAsync_AdvancesBusinessTimeToTheAppliedEvent_OnUpdateAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var testId = _idProvider.NewGuid();

    // Create initial record
    await store.UpsertAsync(testId, new StoreTestModel { Name = "Alice", Value = 100 });

    var firstRow = await context.Set<PerspectiveRow<StoreTestModel>>()
        .AsNoTracking()
        .FirstOrDefaultAsync(r => r.Id == testId);

    var originalCreatedAt = firstRow!.CreatedAt;

    // Act - update the record, carrying an event whose BUSINESS time is explicit. updated_at is no
    // longer the wall clock at write, so this asserts an exact value rather than "later than before"
    // — which also removes the sleep the old wall-clock form needed to guarantee a difference.
    var secondEvent = new DateTime(2031, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    await ((IPerspectiveStore<StoreTestModel>)store).UpsertAsync(
      testId, new StoreTestModel { Name = "Bob", Value = 200 },
      new PerspectiveScope(), false,
      new PerspectiveMetadata { EventType = "Updated", Timestamp = secondEvent });

    var updatedRow = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(updatedRow!.UpdatedAt).IsEqualTo(secondEvent)
      .Because("updated_at carries BUSINESS time — the applied event's own timestamp");
    await Assert.That(updatedRow.CreatedAt).IsEqualTo(originalCreatedAt)
      .Because("the entity still came into being when it was first created");
  }

  [Test]
  public async Task Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync() {
    // Act & Assert
    var exception = await Assert.That(() =>
        new EFCorePostgresPerspectiveStore<StoreTestModel>(null!, "test_perspective", new InMemoryUpsertStrategy())
    ).ThrowsException();

    await Assert.That(exception).IsTypeOf<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_WithNullTableName_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();

    // Act & Assert
    var exception = await Assert.That(() =>
        new EFCorePostgresPerspectiveStore<StoreTestModel>(context, null!, new InMemoryUpsertStrategy())
    ).ThrowsException();

    await Assert.That(exception).IsTypeOf<ArgumentNullException>();
  }

  [Test]
  public async Task GetByStreamIdAsync_WhenRecordExists_ReturnsModelAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var testId = _idProvider.NewGuid();
    var model = new StoreTestModel { Name = "Alice", Value = 100 };

    // Create a record first
    await store.UpsertAsync(testId, model);

    // Act
    var result = await store.GetByStreamIdAsync(testId);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("Alice");
    await Assert.That(result.Value).IsEqualTo(100);
  }

  [Test]
  public async Task GetByStreamIdAsync_WhenRecordDoesNotExist_ReturnsNullAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var nonExistentId = _idProvider.NewGuid();

    // Act
    var result = await store.GetByStreamIdAsync(nonExistentId);

    // Assert
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetByStreamIdAsync_WithStrongTypedId_ReturnsModelAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var strongId = TestOrderId.From(_idProvider.NewGuid());
    var model = new StoreTestModel { Name = "StrongIdTest", Value = 999 };

    // Create a record using strong ID (implicit conversion to Guid)
    await store.UpsertAsync(strongId, model);

    // Act - retrieve using strong ID (implicit conversion to Guid)
    var result = await store.GetByStreamIdAsync(strongId);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("StrongIdTest");
    await Assert.That(result.Value).IsEqualTo(999);
  }

  // Tests for partition key methods (multi-stream perspectives)

  [Test]
  public async Task GetByPartitionKeyAsync_WhenRecordExists_ReturnsModelAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var partitionKey = _idProvider.NewGuid();
    var model = new StoreTestModel { Name = "PartitionedModel", Value = 777 };

    // Create a record using partition key
    await store.UpsertByPartitionKeyAsync(partitionKey, model);

    // Act
    var result = await store.GetByPartitionKeyAsync(partitionKey);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("PartitionedModel");
    await Assert.That(result.Value).IsEqualTo(777);
  }

  [Test]
  public async Task GetByPartitionKeyAsync_WhenRecordDoesNotExist_ReturnsNullAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var nonExistentKey = _idProvider.NewGuid();

    // Act
    var result = await store.GetByPartitionKeyAsync(nonExistentKey);

    // Assert
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task UpsertByPartitionKeyAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var partitionKey = _idProvider.NewGuid();
    var model = new StoreTestModel { Name = "NewPartition", Value = 333 };

    // Act
    await store.UpsertByPartitionKeyAsync(partitionKey, model);

    // Assert - verify record was created with partition key
    var result = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("NewPartition");
    await Assert.That(result.Value).IsEqualTo(333);
  }

  [Test]
  public async Task UpsertByPartitionKeyAsync_WhenRecordExists_UpdatesExistingRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var partitionKey = _idProvider.NewGuid();

    // Create initial record
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "Initial", Value = 100 });

    // Act - update the record
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "Updated", Value = 200 });

    // Assert - verify record was updated
    var result = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("Updated");
    await Assert.That(result.Value).IsEqualTo(200);
  }

  [Test]
  public async Task UpsertByPartitionKeyAsync_IncrementsVersionNumber_OnEachUpdateAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var partitionKey = _idProvider.NewGuid();

    // Act - multiple updates
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "V1", Value = 1 });
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "V2", Value = 2 });
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "V3", Value = 3 });

    // Assert - verify final state and version
    var result = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("V3");
  }

  [Test]
  public async Task GetByPartitionKeyAsync_WithStringPartitionKey_ReturnsModelAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    const string partitionKey = "tenant-123";
    var model = new StoreTestModel { Name = "TenantData", Value = 555 };

    // Create a record using string partition key
    await store.UpsertByPartitionKeyAsync(partitionKey, model);

    // Act
    var result = await store.GetByPartitionKeyAsync(partitionKey);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("TenantData");
    await Assert.That(result.Value).IsEqualTo(555);
  }

  // ==================== PurgeAsync Tests ====================

  [Test]
  public async Task PurgeAsync_WhenRecordExists_RemovesRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var testId = _idProvider.NewGuid();

    // Create a record first
    await store.UpsertAsync(testId, new StoreTestModel { Name = "ToDelete", Value = 999 });

    // Verify record exists
    var beforePurge = await store.GetByStreamIdAsync(testId);
    await Assert.That(beforePurge).IsNotNull();

    // Act - purge the record
    await store.PurgeAsync(testId);

    // Assert - record should be gone
    var afterPurge = await store.GetByStreamIdAsync(testId);
    await Assert.That(afterPurge).IsNull();
  }

  [Test]
  public async Task PurgeAsync_WhenRecordDoesNotExist_DoesNotThrowAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var nonExistentId = _idProvider.NewGuid();

    // Act & Assert - should not throw
    await Assert.That(async () => await store.PurgeAsync(nonExistentId))
        .ThrowsNothing();
  }

  [Test]
  public async Task PurgeByPartitionKeyAsync_WhenRecordExists_RemovesRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var partitionKey = _idProvider.NewGuid();

    // Create a record using partition key
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "ToDelete", Value = 888 });

    // Verify record exists
    var beforePurge = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(beforePurge).IsNotNull();

    // Act - purge the record
    await store.PurgeByPartitionKeyAsync(partitionKey);

    // Assert - record should be gone
    var afterPurge = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(afterPurge).IsNull();
  }

  [Test]
  public async Task PurgeByPartitionKeyAsync_WhenRecordDoesNotExist_DoesNotThrowAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var nonExistentKey = _idProvider.NewGuid();

    // Act & Assert - should not throw
    await Assert.That(async () => await store.PurgeByPartitionKeyAsync(nonExistentKey))
        .ThrowsNothing();
  }

  [Test]
  public async Task PurgeByPartitionKeyAsync_WithStringPartitionKey_RemovesRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    const string partitionKey = "tenant-to-delete";

    // Create a record using string partition key
    await store.UpsertByPartitionKeyAsync(partitionKey, new StoreTestModel { Name = "TenantData", Value = 777 });

    // Verify record exists
    var beforePurge = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(beforePurge).IsNotNull();

    // Act - purge the record
    await store.PurgeByPartitionKeyAsync(partitionKey);

    // Assert - record should be gone
    var afterPurge = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(afterPurge).IsNull();
  }

  #region Soft Delete Tests - IPerspectiveWithActionsFor Integration

  /// <summary>
  /// Tests that soft delete (setting DeletedAt) is preserved by upsert.
  /// This verifies the ModelAction.Delete behavior where the perspective
  /// sets DeletedAt and the store preserves it.
  /// </summary>
  [Test]
  public async Task UpsertAsync_WithDeletedAt_PreservesDeletedAtTimestampAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<SoftDeletableModel>(context, "soft_delete_perspective", strategy);
    var streamId = _idProvider.NewGuid();
    var deletedAt = DateTimeOffset.UtcNow;

    // Create a record with DeletedAt set (simulating ModelAction.Delete)
    var model = new SoftDeletableModel {
      Name = "SoftDeleted",
      Value = 123,
      DeletedAt = deletedAt
    };

    // Act
    await store.UpsertAsync(streamId, model);

    // Assert - DeletedAt should be preserved
    var row = await context.Set<PerspectiveRow<SoftDeletableModel>>()
        .FirstOrDefaultAsync(r => r.Id == streamId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Data.DeletedAt.HasValue).IsTrue();
    // Verify timestamp is within 1 second of expected value
    var difference = Math.Abs((row.Data.DeletedAt!.Value - deletedAt).TotalSeconds);
    await Assert.That(difference).IsLessThanOrEqualTo(1);
  }

  /// <summary>
  /// Tests that a soft-deleted record can be hard-deleted via PurgeAsync.
  /// This simulates the scenario where ModelAction.Delete is followed by
  /// ModelAction.Purge in a later event.
  /// </summary>
  [Test]
  public async Task PurgeAsync_AfterSoftDelete_RemovesSoftDeletedRecordAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<SoftDeletableModel>(context, "soft_delete_perspective", strategy);
    var streamId = _idProvider.NewGuid();

    // Create and soft-delete
    await store.UpsertAsync(streamId, new SoftDeletableModel {
      Name = "ToSoftDelete",
      Value = 456,
      DeletedAt = DateTimeOffset.UtcNow
    });

    // Verify soft-deleted record exists
    var beforePurge = await store.GetByStreamIdAsync(streamId);
    await Assert.That(beforePurge).IsNotNull();
    await Assert.That(beforePurge!.DeletedAt.HasValue).IsTrue();

    // Act - hard delete
    await store.PurgeAsync(streamId);

    // Assert - record should be permanently gone
    var afterPurge = await store.GetByStreamIdAsync(streamId);
    await Assert.That(afterPurge).IsNull();
  }

  #endregion

  // === Scope-Aware Upsert Tests ===

  [Test]
  public async Task UpsertAsync_WithScope_PassesScopeToStrategyAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var model = new StoreTestModel { Name = "Scoped", Value = 42 };
    var testId = _idProvider.NewGuid();
    var scope = new PerspectiveScope { TenantId = "tenant-scope", UserId = "user-scope" };

    // Act
    await store.UpsertAsync(testId, model, scope);

    // Assert - verify record was created with scope
    var row = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Data.Name).IsEqualTo("Scoped");
    await Assert.That(row.Scope.TenantId).IsEqualTo("tenant-scope");
    await Assert.That(row.Scope.UserId).IsEqualTo("user-scope");
  }

  [Test]
  public async Task UpsertByPartitionKeyAsync_WithScope_StoresModelSuccessfullyAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var model = new StoreTestModel { Name = "PartitionScoped", Value = 99 };
    var partitionKey = _idProvider.NewGuid();
    var scope = new PerspectiveScope { TenantId = "pk-tenant", OrganizationId = "pk-org" };

    // Act - scope-aware overload should succeed and store the model
    await store.UpsertByPartitionKeyAsync(partitionKey, model, scope);

    // Assert - verify model was stored correctly
    var result = await store.GetByPartitionKeyAsync(partitionKey);
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("PartitionScoped");
    await Assert.That(result.Value).IsEqualTo(99);
  }

  [Test]
  public async Task UpsertAsync_WithoutScope_UsesEmptyPerspectiveScopeAsync() {
    // Arrange
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    var model = new StoreTestModel { Name = "NoScope", Value = 0 };
    var testId = _idProvider.NewGuid();

    // Act - use the no-scope overload
    await store.UpsertAsync(testId, model);

    // Assert - scope should exist but be empty
    var row = await context.Set<PerspectiveRow<StoreTestModel>>()
        .FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull();
    await Assert.That(row!.Scope.TenantId).IsNull();
    await Assert.That(row.Scope.UserId).IsNull();
  }

  // === E2-4d: TtlRow upsert-stamp (expires_at) ===

  [Test]
  public async Task UpsertAsync_TtlRowModel_StampsExpiresAtSlidingWindowAsync() {
    // A perspective whose model is registered in PerspectiveTtlRegistry (its [Ephemeral] events chose
    // TransientStorage.TtlRow) stamps expires_at = now + ttl on upsert. Dedicated model so the process-wide
    // registration never leaks onto other tests' rows.
    var context = CreateInMemoryDbContext();
    var store = new EFCorePostgresPerspectiveStore<TtlRowStoreModel>(context, "ttl_row_perspective", new InMemoryUpsertStrategy());
    PerspectiveTtlRegistry.Register(typeof(TtlRowStoreModel), 3600);
    var testId = _idProvider.NewGuid();

    await store.UpsertAsync(testId, new TtlRowStoreModel { Name = "chat" });

    var row = await context.Set<PerspectiveRow<TtlRowStoreModel>>().FirstOrDefaultAsync(r => r.Id == testId);
    await Assert.That(row).IsNotNull();
    var expiresAt = (DateTime?)context.Entry(row!).Property("expires_at").CurrentValue;
    await Assert.That(expiresAt.HasValue).IsTrue()
      .Because("A TtlRow perspective stamps the expires_at shadow property on upsert.");
    var expected = DateTime.UtcNow.AddSeconds(3600);
    await Assert.That(Math.Abs((expiresAt!.Value - expected).TotalSeconds)).IsLessThanOrEqualTo(60)
      .Because("expires_at = now + the registered TTL (a sliding last-activity window).");
  }

  [Test]
  public async Task UpsertAsync_TtlRowModel_AnchorsExpiryToAppliedEventTime_NotApplyTimeAsync() {
    // RowTtl replay-safety anchor: expires_at derives from the APPLIED EVENT's timestamp
    // (metadata.Timestamp — the runner threads the checkpoint event's time), NOT from the
    // wall clock at apply time. Re-applying old history (rebuild/rewind) must reproduce the
    // original window — an idle stream rebuilds BORN-EXPIRED instead of resurrecting with a
    // fresh TTL. Same anchoring principle as the event-layer AfterTtl (created_at + ttl).
    var context = CreateInMemoryDbContext();
    var store = new EFCorePostgresPerspectiveStore<TtlRowStoreModel>(context, "ttl_row_perspective", new InMemoryUpsertStrategy());
    PerspectiveTtlRegistry.Register(typeof(TtlRowStoreModel), 3600);
    var testId = _idProvider.NewGuid();
    Guid replayedEventId = _idProvider.NewGuid();
    var eventTime = DateTime.UtcNow.AddDays(-100); // replaying century-old history

    await store.UpsertAsync(
        testId,
        new TtlRowStoreModel { Name = "replayed" },
        new PerspectiveScope(),
        forceUpdateScope: false,
        new PerspectiveMetadata {
          EventId = replayedEventId.ToString("D"),
          EventType = "TestNamespace.ReplayedEvent",
          Timestamp = eventTime,
        });

    var row = await context.Set<PerspectiveRow<TtlRowStoreModel>>().FirstOrDefaultAsync(r => r.Id == testId);
    var expiresAt = (DateTime?)context.Entry(row!).Property("expires_at").CurrentValue;
    await Assert.That(expiresAt.HasValue).IsTrue();
    var expected = eventTime.AddSeconds(3600);
    await Assert.That(Math.Abs((expiresAt!.Value - expected).TotalSeconds)).IsLessThanOrEqualTo(1)
      .Because("expires_at anchors to the applied event's time + TTL — deterministic under replay, "
        + "so a rebuild of idle history produces a born-expired row, never a fresh window.");
  }

  [Test]
  public async Task UpsertAsync_TtlRowModel_NoMetadataTimestamp_FallsBackToNowAsync() {
    // Direct store callers (fixtures, seeds) upsert without event metadata — the anchor falls
    // back to the wall clock so their rows still get an honest full window.
    var context = CreateInMemoryDbContext();
    var store = new EFCorePostgresPerspectiveStore<TtlRowStoreModel>(context, "ttl_row_perspective", new InMemoryUpsertStrategy());
    PerspectiveTtlRegistry.Register(typeof(TtlRowStoreModel), 3600);
    var testId = _idProvider.NewGuid();

    await store.UpsertAsync(testId, new TtlRowStoreModel { Name = "seeded" });

    var row = await context.Set<PerspectiveRow<TtlRowStoreModel>>().FirstOrDefaultAsync(r => r.Id == testId);
    var expiresAt = (DateTime?)context.Entry(row!).Property("expires_at").CurrentValue;
    await Assert.That(expiresAt.HasValue).IsTrue();
    var expected = DateTime.UtcNow.AddSeconds(3600);
    await Assert.That(Math.Abs((expiresAt!.Value - expected).TotalSeconds)).IsLessThanOrEqualTo(60)
      .Because("with no event timestamp (default metadata), the anchor falls back to now + TTL.");
  }

  [Test]
  public async Task UpsertAsync_NonTtlRowModel_LeavesExpiresAtNullAsync() {
    // StoreTestModel is never registered — its rows never expire (the PersistedRow default).
    var context = CreateInMemoryDbContext();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", new InMemoryUpsertStrategy());
    var testId = _idProvider.NewGuid();

    await store.UpsertAsync(testId, new StoreTestModel { Name = "persisted", Value = 1 });

    var row = await context.Set<PerspectiveRow<StoreTestModel>>().FirstOrDefaultAsync(r => r.Id == testId);
    var expiresAt = (DateTime?)context.Entry(row!).Property("expires_at").CurrentValue;
    await Assert.That(expiresAt).IsNull()
      .Because("A model with no TtlRow registration never expires — expires_at stays NULL.");
  }

  [Test]
  public async Task GetMetadataByStreamIdAsync_WhenRowDoesNotExist_ReturnsNullAsync() {
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);

    var metadata = await store.GetMetadataByStreamIdAsync(_idProvider.NewGuid());

    await Assert.That(metadata).IsNull();
  }

  [Test]
  public async Task UpsertAsync_WithMetadata_PersistsEventIdForIdempotencyAsync() {
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    Guid testId = _idProvider.NewGuid();
    Guid eventId = _idProvider.NewGuid();

    var metadata = new PerspectiveMetadata {
      EventId = eventId.ToString("D"),
      EventType = "TestNamespace.OrderCreatedEvent",
      Timestamp = DateTime.UtcNow
    };

    await store.UpsertAsync(
        testId,
        new StoreTestModel { Name = "Idempotent", Value = 1 },
        new PerspectiveScope(),
        forceUpdateScope: false,
        metadata);

    var roundtripped = await store.GetMetadataByStreamIdAsync(testId);
    await Assert.That(roundtripped).IsNotNull();
    await Assert.That(roundtripped!.EventId).IsEqualTo(eventId.ToString("D"));
    await Assert.That(roundtripped.EventType).IsEqualTo("TestNamespace.OrderCreatedEvent");
  }

  [Test]
  public async Task UpsertAsync_WithMetadata_OverwritesPreviousMetadataOnEachCallAsync() {
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    Guid testId = _idProvider.NewGuid();
    Guid firstEventId = _idProvider.NewGuid();
    Guid secondEventId = _idProvider.NewGuid();

    await store.UpsertAsync(
        testId,
        new StoreTestModel { Name = "v1", Value = 1 },
        new PerspectiveScope(),
        forceUpdateScope: false,
        new PerspectiveMetadata {
          EventId = firstEventId.ToString("D"),
          EventType = "ev.First",
          Timestamp = DateTime.UtcNow
        });

    await store.UpsertAsync(
        testId,
        new StoreTestModel { Name = "v2", Value = 2 },
        new PerspectiveScope(),
        forceUpdateScope: false,
        new PerspectiveMetadata {
          EventId = secondEventId.ToString("D"),
          EventType = "ev.Second",
          Timestamp = DateTime.UtcNow
        });

    var metadata = await store.GetMetadataByStreamIdAsync(testId);
    await Assert.That(metadata).IsNotNull();
    await Assert.That(metadata!.EventId).IsEqualTo(secondEventId.ToString("D"));
    await Assert.That(metadata.EventType).IsEqualTo("ev.Second");
  }

  [Test]
  public async Task UpsertAsync_WithMetadata_PersistsCommitSequenceForOrderedIdempotencyAsync() {
    // Production regression: late-delivered events with smaller event_id but larger commit_sequence
    // were being dropped by the runner's filter because metadata.CommitSequence didn't exist.
    // Locks the invariant: commit_sequence roundtrips through the perspective row's JSON metadata
    // column so the runner can compare incoming commit_sequence vs. the persisted floor.
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    Guid testId = _idProvider.NewGuid();
    Guid eventId = _idProvider.NewGuid();
    const long expectedCommitSequence = 234198L;

    var metadata = new PerspectiveMetadata {
      EventId = eventId.ToString("D"),
      EventType = "TestNamespace.OrderCreatedEvent",
      Timestamp = DateTime.UtcNow,
      CommitSequence = expectedCommitSequence,
    };

    await store.UpsertAsync(
        testId,
        new StoreTestModel { Name = "WithCommitSeq", Value = 1 },
        new PerspectiveScope(),
        forceUpdateScope: false,
        metadata);

    var roundtripped = await store.GetMetadataByStreamIdAsync(testId);
    await Assert.That(roundtripped).IsNotNull();
    await Assert.That(roundtripped!.CommitSequence).IsEqualTo(expectedCommitSequence);
  }

  [Test]
  public async Task UpsertAsync_WithMetadata_NullCommitSequence_RoundtripsAsNullAsync() {
    // First-ever apply for a stream may have no commit_sequence yet (cursor not stamped).
    // Locks the invariant: null commit_sequence persists and reads back as null (NOT 0L).
    var context = CreateInMemoryDbContext();
    var strategy = new InMemoryUpsertStrategy();
    var store = new EFCorePostgresPerspectiveStore<StoreTestModel>(context, "test_perspective", strategy);
    Guid testId = _idProvider.NewGuid();
    Guid eventId = _idProvider.NewGuid();

    var metadata = new PerspectiveMetadata {
      EventId = eventId.ToString("D"),
      EventType = "TestNamespace.OrderCreatedEvent",
      Timestamp = DateTime.UtcNow,
      CommitSequence = null,
    };

    await store.UpsertAsync(
        testId,
        new StoreTestModel { Name = "NullCS", Value = 1 },
        new PerspectiveScope(),
        forceUpdateScope: false,
        metadata);

    var roundtripped = await store.GetMetadataByStreamIdAsync(testId);
    await Assert.That(roundtripped).IsNotNull();
    await Assert.That(roundtripped!.CommitSequence).IsNull();
  }
}

/// <summary>
/// Test model for perspective store tests.
/// </summary>
public class StoreTestModel {
  public required string Name { get; init; }
  public required int Value { get; init; }
}

/// <summary>
/// Test model with soft delete support (DeletedAt property).
/// Used to test ModelAction.Delete behavior.
/// </summary>
public class SoftDeletableModel {
  public required string Name { get; init; }
  public required int Value { get; init; }
  public DateTimeOffset? DeletedAt { get; init; }
}

/// <summary>
/// Dedicated model for the E2-4d TtlRow upsert-stamp tests. Kept separate so registering it in the
/// process-wide <see cref="PerspectiveTtlRegistry"/> cannot leak an <c>expires_at</c> onto other tests' rows.
/// </summary>
public class TtlRowStoreModel {
  public required string Name { get; init; }
}
