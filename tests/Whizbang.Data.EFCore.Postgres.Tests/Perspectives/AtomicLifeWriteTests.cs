// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The Entity Framework driver's atomic write of a record that moves between lives (#3063): a record the write inserts
/// finding its key held is a conflict, any other failure is the database's own; a move writes the row's expiry and, when
/// asked, its scope; and a write whose conflict target a key swap made stale reads the table's key again and writes again.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class AtomicLifeWriteTests {
  private const string TTL_KEY = "PerspectiveTtlRegistry.LivesOrder";
  private static readonly Guid _live = PerspectiveLives.LiveKey;

  [Test]
  public async Task AnInsertOntoAHeldKey_IsAConflict_AndAMoveOntoOne_IsTheDatabasesErrorAsync() {
    await using var db = await LivesDatabase.CreateAsync("life_held");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, deleting, DateTimeOffset.UnixEpoch, "deleted");
    await using var context = db.Context();
    IPerspectiveStore<LivesOrder> store = new EFCorePostgresPerspectiveStore<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(null, _live, null))) {
      await Assert.That(() => store.UpsertAsync(stream, new LivesOrder { OrderId = stream, Name = "second live" }))
        .Throws<PerspectiveRowConflictException>().Because("a second live record of one stream is another writer's");
    }
    PostgresException? moved;
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(_live, deleting, DateTimeOffset.UnixEpoch))) {
      moved = await Assert.ThrowsAsync<PostgresException>(() => store.UpsertAsync(stream, new LivesOrder { OrderId = stream, Name = "moved" }));
    }

    await Assert.That(moved!.SqlState).IsEqualTo(PostgresErrorCodes.UniqueViolation)
      .Because("a move is not an insert: a key it lands on held by another record is the database's error");
  }

  [Test]
  [NotInParallel(TTL_KEY)]   // registers a TTL for LivesOrder in the process-wide PerspectiveTtlRegistry, which other tests read
  public async Task AMove_WritesTheRowsExpiry_AndTheScopeWhenAskedAsync() {
    await using var db = await LivesDatabase.CreateAsync("life_move");
    await db.ExecuteAsync($"ALTER TABLE {LivesDatabase.ORDER_TABLE} ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");
    await using var context = db.Context();
    PerspectiveTtlRegistry.Register(typeof(LivesOrder), 3600);
    try {
      using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(_live, deleting, DateTimeOffset.UnixEpoch))) {
        await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
          context, LivesDatabase.ORDER_TABLE, stream, new LivesOrder { OrderId = stream, Name = "deleted" },
          new PerspectiveMetadata { EventType = "Deleted", EventId = deleting.ToString("D"), Timestamp = DateTime.UnixEpoch },
          new PerspectiveScope { TenantId = "tenant-moved" }, forceUpdateScope: true, PerspectiveRowVersion.Unchecked);
      }
    } finally {
      PerspectiveTtlRegistry.Register(typeof(LivesOrder), -1);
    }

    var tenant = await db.ScalarAsync<string>(
      $"SELECT scope->>'t' FROM {LivesDatabase.ORDER_TABLE} WHERE id = @id AND deleted_id = @d", ("id", stream), ("d", deleting));
    var expires = await db.ScalarAsync<DateTime?>(
      $"SELECT expires_at FROM {LivesDatabase.ORDER_TABLE} WHERE id = @id AND deleted_id = @d", ("id", stream), ("d", deleting));
    await Assert.That(tenant).IsEqualTo("tenant-moved").Because("the move set the scope it was asked to");
    await Assert.That(expires.HasValue).IsTrue().Because("a TTL model's record keeps its sliding expiry through a move");
  }

  [Test]
  public async Task AWrite_AfterTheTablesKeyWasSwapped_ReadsTheKeyAgain_AndLandsAsync() {
    const string TABLE = "wh_per_swapped_key__store";
    await using var db = await LivesDatabase.CreateAsync("life_swap");
    await db.ExecuteAsync($"""
      CREATE TABLE {TABLE} (
        id UUID PRIMARY KEY,
        deleted_id UUID NOT NULL DEFAULT '{_live}',
        deleted_at TIMESTAMPTZ,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL)
      """);
    var stream = Guid.CreateVersion7();
    await _upsertAsync(db.ConnectionString, TABLE, stream, "before");
    await db.ExecuteAsync($"ALTER TABLE {TABLE} DROP CONSTRAINT {TABLE}_pkey, ADD PRIMARY KEY (id, deleted_id)");

    await _upsertAsync(db.ConnectionString, TABLE, stream, "after");

    await Assert.That(await db.ScalarAsync<string>($"SELECT data->>'Name' FROM {TABLE} WHERE id = @id", ("id", stream)))
      .IsEqualTo("after").Because("the conflict target the old key named is stale; the write reads the key again and writes again");
    await Assert.That(await db.ScalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE id = @id", ("id", stream))).IsEqualTo(1L);
  }

  private sealed class UnmappedContext(DbContextOptions<UnmappedContext> options) : DbContext(options);

  // The atomic write takes its table by name, so a table the context does not map is written as it stands.
  private static async Task _upsertAsync(string connectionString, string table, Guid id, string name) {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new UnmappedContext(new DbContextOptionsBuilder<UnmappedContext>().UseNpgsql(connectionString)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
      context, table, id, new LivesOrder { OrderId = id, Name = name },
      new PerspectiveMetadata { EventType = "Changed", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UnixEpoch },
      new PerspectiveScope());
  }
}
