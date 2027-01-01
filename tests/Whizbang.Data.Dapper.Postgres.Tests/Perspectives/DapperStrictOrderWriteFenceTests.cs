// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// #2788, strict order on the Dapper driver: the per-stream store's row writes and purges carry the cursor fence in scope,
/// as the Entity Framework writes do. A write whose cursor moved on, or that a rebuild's live hold refuses, lands nowhere
/// and throws <see cref="PerspectiveCursorMovedException"/>; a rebuild's own write under its hold lands; a write with no
/// fence in scope is the statement it always was.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
public class DapperStrictOrderWriteFenceTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_strict_fence__store";
  private const string PERSPECTIVE = "DapperStrictFenceProbe";
  private JsonSerializerOptions _jsonOptions = null!;

  [Before(Test)]
  public async Task CreatePerspectiveTableAsync() {
    await _execAsync($"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (" +
        "id UUID PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL DEFAULT '{}'::jsonb, " +
        "scope JSONB NOT NULL DEFAULT '{}'::jsonb, created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), " +
        "updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    _jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine(
        DapperPerspectiveTestJsonContext.Default, global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
  }

  [Test]
  public async Task AStaleFenceThrows_ACurrentOneWrites_AndAWriteWithNoFenceIsWrittenAsBeforeAsync() {
    var (stale, current, unfenced) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(stale, generation: 2);
    await _cursorAsync(current, generation: 2);
    var store = _store();

    PerspectiveCursorMovedException? thrown;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      thrown = await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.UpsertAsync(stale, _model("stale")));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 2))) {
      await store.UpsertAsync(current, _model("current"));
    }
    await store.UpsertAsync(unfenced, _model("unfenced"));

    await Assert.That(thrown!.StreamId).IsEqualTo(stale);
    await Assert.That(await store.GetByStreamIdAsync(stale)).IsNull().Because("a write whose cursor moved on never commits");
    await Assert.That((await store.GetByStreamIdAsync(current))!.Name).IsEqualTo("current");
    await Assert.That((await store.GetByStreamIdAsync(unfenced))!.Name).IsEqualTo("unfenced");
  }

  [Test]
  public async Task AVersionCheckedUpdate_AndAnInsertIfAbsent_WithAStaleFence_LandNowhereAsync() {
    var (updated, inserted) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var store = _store();
    await store.UpsertAsync(updated, _model("before"));
    await _cursorAsync(updated, generation: 3);
    await _cursorAsync(inserted, generation: 3);
    var xmin = Convert.ToInt64(await _scalarAsync($"SELECT xmin::text::bigint FROM {TABLE_NAME} WHERE id = '{updated}'"),
      System.Globalization.CultureInfo.InvariantCulture);

    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(updated, PERSPECTIVE, 2))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.TryUpsertAsync(
        updated, _model("stale update"), new PerspectiveScope(), false, _meta(), PerspectiveRowVersion.Of(xmin)));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(inserted, PERSPECTIVE, 2))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.TryUpsertAsync(
        inserted, _model("stale insert"), new PerspectiveScope(), false, _meta(), PerspectiveRowVersion.Absent));
    }

    await Assert.That((await store.GetByStreamIdAsync(updated))!.Name).IsEqualTo("before");
    await Assert.That(await store.GetByStreamIdAsync(inserted)).IsNull();
  }

  [Test]
  public async Task APurgeWithAStaleFence_LeavesTheRow_AndACurrentOnePurgesItAsync() {
    var stream = Guid.CreateVersion7();
    var store = _store();
    await store.UpsertAsync(stream, _model("kept"));
    await _cursorAsync(stream, generation: 4);

    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stream, PERSPECTIVE, 3))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.PurgeAsync(stream));
    }
    var afterStale = await store.GetByStreamIdAsync(stream);
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stream, PERSPECTIVE, 4))) {
      await store.PurgeAsync(stream);
    }

    await Assert.That(afterStale).IsNotNull();
    await Assert.That(await store.GetByStreamIdAsync(stream)).IsNull();
  }

  [Test]
  public async Task WhileARebuildHoldsTheCursor_AWorkersWriteThrows_AndTheRebuildsLandsAsync() {
    var (stream, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var generation = (await new DapperPerspectiveRebuildHolds(ConnectionString)
      .TakeAsync(PERSPECTIVE, [stream], holder, TimeSpan.FromMinutes(5)))[stream];
    var store = _store();

    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stream, PERSPECTIVE, generation))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.UpsertAsync(stream, _model("worker")));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stream, PERSPECTIVE, generation, holder))) {
      await store.UpsertAsync(stream, _model("rebuild"));
    }

    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("rebuild");
  }

  private DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> _store() =>
    new(ConnectionString, TABLE_NAME, _jsonOptions);

  private static DapperPostgresPerspectiveStoreTests.TestModel _model(string name) => new() { Name = name };

  private static PerspectiveMetadata _meta() => new() {
    EventType = "DapperStrictFenceEvent",
    EventId = Guid.CreateVersion7().ToString("D"),
    Timestamp = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc),
  };

  private async Task _cursorAsync(Guid stream, long generation) {
    await _execAsync($"INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES ('{stream}', '{PERSPECTIVE}', 2)");
    await _execAsync($"UPDATE wh_perspective_cursors SET generation = {generation} WHERE stream_id = '{stream}' AND perspective_name = '{PERSPECTIVE}'");
  }

  private async Task<object?> _scalarAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    return await cmd.ExecuteScalarAsync();
  }

  private async Task _execAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
