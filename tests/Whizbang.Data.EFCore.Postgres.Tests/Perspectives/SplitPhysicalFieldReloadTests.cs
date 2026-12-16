// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A Split perspective keeps its promoted fields only in their columns. The model a later event is
/// applied to has to be read back with those values, because the runner writes every promoted column
/// from the model it applied: a model loaded without them would write their defaults over the stored
/// values, silently, on every event that does not set them.
/// </summary>
/// <remarks>Driven through the generated runner, so the load, the apply and the write are the ones an application runs.</remarks>
[Category("Shard2")]
public class SplitPhysicalFieldReloadTests : EFCoreTestBase {
  private const string TABLE_NAME = "wh_per_split_reload__store";

  private static SplitReloadPerspectiveRunner _runner(InMemoryEventStore eventStore, WorkCoordinationDbContext context) {
    var services = new ServiceCollection();
    services.AddTransient<SplitReloadPerspective>();
    services.AddLogging();
    var provider = services.BuildServiceProvider();
    return new SplitReloadPerspectiveRunner(
        provider,
        provider.GetRequiredService<ILogger<SplitReloadPerspectiveRunner>>(),
        eventStore,
        new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME),
        provider.GetRequiredService<IServiceScopeFactory>());
  }

  private static async Task _appendAsync<TEvent>(InMemoryEventStore eventStore, Guid streamId, TEvent payload)
      where TEvent : IEvent {
    await eventStore.AppendAsync(streamId, new MessageEnvelope<TEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = []
    });
  }

  private sealed record StoredColumns(string? Status, int Priority, string? Note);

  private async Task<StoredColumns> _readColumnsAsync(Guid streamId) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        $"SELECT status, priority, data ->> 'Note' FROM {TABLE_NAME} WHERE id = @id", connection);
    command.Parameters.AddWithValue("id", streamId);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new StoredColumns(
        await reader.IsDBNullAsync(0) ? null : reader.GetString(0),
        reader.GetInt32(1),
        await reader.IsDBNullAsync(2) ? null : reader.GetString(2));
  }

  private async Task _runAsync(InMemoryEventStore eventStore, Guid streamId, Guid? lastProcessedEventId, int expectedEvents) {
    await using var context = CreateDbContext();
    var result = await _runner(eventStore, context).RunAsync(streamId, TABLE_NAME, lastProcessedEventId, CancellationToken.None);
    await Assert.That(result.EventsProcessed).IsEqualTo(expectedEvents);
  }

  /// <summary>
  /// In a blue-green rebuild's flow the store reads the shadow table with SQL (EF Core cannot map a JSON complex
  /// property over a raw query), and a Split model still comes back with its promoted columns (#1025).
  /// </summary>
  [Test]
  public async Task Load_InARedirectedFlow_ReadsTheShadowRowWithItsPromotedColumnsAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      await using var command = new NpgsqlCommand($"CREATE TABLE {TABLE_NAME}_bg (LIKE {TABLE_NAME} INCLUDING ALL)", connection);
      await command.ExecuteNonQueryAsync();
    }

    using (PerspectiveTableRedirect.Begin(TABLE_NAME, TABLE_NAME + "_bg")) {
      await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "active", Priority = 7 });
      await _runAsync(eventStore, streamId, null, expectedEvents: 1);
      await using var context = CreateDbContext();
      var store = new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME);

      var model = await store.GetByStreamIdAsync(streamId);

      await Assert.That(model!.Status).IsEqualTo("active");
      await Assert.That(model.Priority).IsEqualTo(7);
      await Assert.That(await store.GetByStreamIdAsync(Guid.CreateVersion7())).IsNull();
    }
  }

  [Test]
  public async Task Apply_AnEventThatLeavesThePromotedFieldsAlone_KeepsTheirColumnsAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "active", Priority = 7 });
    await _runAsync(eventStore, streamId, null, expectedEvents: 1);

    var afterFirst = await _readColumnsAsync(streamId);
    await Assert.That(afterFirst.Status).IsEqualTo("active");
    await Assert.That(afterFirst.Priority).IsEqualTo(7);

    // A later run, on a fresh context, applies an event that only changes the document field.
    await _appendAsync(eventStore, streamId, new SplitReloadNoteChangedEvent { StreamId = streamId, Note = "second" });
    await _runAsync(eventStore, streamId, null, expectedEvents: 1);

    var afterSecond = await _readColumnsAsync(streamId);
    await Assert.That(afterSecond.Note).IsEqualTo("second")
      .Because("the second event was applied and written");
    await Assert.That(afterSecond.Status).IsEqualTo("active")
      .Because("an event that does not touch a promoted field must not overwrite its column with a default");
    await Assert.That(afterSecond.Priority).IsEqualTo(7)
      .Because("an event that does not touch a promoted field must not overwrite its column with a default");
  }

  [Test]
  public async Task GetByStreamIdAsync_ReturnsThePromotedFieldsFromTheirColumnsAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "queued", Priority = 3 });
    await _appendAsync(eventStore, streamId, new SplitReloadNoteChangedEvent { StreamId = streamId, Note = "first" });
    await _runAsync(eventStore, streamId, null, expectedEvents: 2);

    await using var context = CreateDbContext();
    var model = await new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME).GetByStreamIdAsync(streamId);

    await Assert.That(model).IsNotNull();
    await Assert.That(model!.Status).IsEqualTo("queued")
      .Because("a Split field lives only in its column, so the load must read it from there");
    await Assert.That(model.Priority).IsEqualTo(3);
    await Assert.That(model.Note).IsEqualTo("first");
    await Assert.That(context.ChangeTracker.Entries().Count()).IsEqualTo(0)
      .Because("the load leaves nothing tracked for the write that follows it");
  }
  /// <summary>
  /// A Split model's deleted record archived apart from its stream (#3063) is read back with its promoted fields: the
  /// archive holds the whole record, columns included, and the read puts it over the table's shape.
  /// </summary>
  [Test]
  public async Task ReadArchivedLives_OfASplitModel_ReturnsThePromotedFieldsFromTheArchivedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "closed", Priority = 4 });
    await _appendAsync(eventStore, streamId, new SplitReloadNoteChangedEvent { StreamId = streamId, Note = "kept" });
    await _runAsync(eventStore, streamId, null, expectedEvents: 2);
    var deleting = Guid.CreateVersion7();
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      await using var command = new NpgsqlCommand(
          $"UPDATE {TABLE_NAME} SET deleted_id = @d, deleted_at = '1970-01-02T00:00:00Z' WHERE id = @id; "
          + $"SELECT wh_archive_deleted_lives('{TABLE_NAME}', interval '1 day', 10);", connection);
      command.Parameters.AddWithValue("d", deleting);
      command.Parameters.AddWithValue("id", streamId);
      await command.ExecuteNonQueryAsync();
    }

    await using var context = CreateDbContext();
    IPerspectiveStore<SplitReloadModel> store = new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME);
    var archived = await store.ReadArchivedLivesAsync(streamId);

    await Assert.That(archived.Count).IsEqualTo(1);
    await Assert.That(archived[0].DeletedId).IsEqualTo(deleting);
    await Assert.That(archived[0].Model.Status).IsEqualTo("closed")
      .Because("a Split field lives only in its column, which the archive keeps with the record");
    await Assert.That(archived[0].Model.Priority).IsEqualTo(4);
    await Assert.That(archived[0].Model.Note).IsEqualTo("kept");
  }

  // #3063: a Split model's deleted record still in the table is read with its promoted fields from its columns; the reads
  // join the caller's transaction, and a stream whose records were all archived is read from the archive in it too.
  [Test]
  public async Task ReadLatestDeletedLife_OfASplitModel_InTheTableOrArchived_HasThePromotedFields_InTheCallersTransactionAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "closed", Priority = 4 });
    await _runAsync(eventStore, streamId, null, expectedEvents: 1);
    var deleting = Guid.CreateVersion7();
    await _executeAsync($"UPDATE {TABLE_NAME} SET deleted_id = '{deleting}', deleted_at = '1970-01-02T00:00:00Z' WHERE id = '{streamId}'");

    await using var context = CreateDbContext();
    IPerspectiveStore<SplitReloadModel> store = new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME);
    await using var transaction = await context.Database.BeginTransactionAsync();
    var inTable = await store.ReadLatestDeletedLifeAsync(streamId);
    var among = await store.DeletedAmongAsync([streamId]);
    await transaction.CommitAsync();
    await _executeAsync($"SELECT wh_archive_deleted_lives('{TABLE_NAME}', interval '1 day', 10)");
    await using var archiving = await context.Database.BeginTransactionAsync();
    var archived = await store.ReadLatestDeletedLifeAsync(streamId);
    await store.RemoveDeletedLivesAsync(streamId, [deleting]);
    await archiving.CommitAsync();

    await Assert.That(inTable!.DeletedId).IsEqualTo(deleting);
    await Assert.That((inTable.Model.Status, inTable.Model.Priority)).IsEqualTo(("closed", 4))
      .Because("a Split field lives only in its column, which the deleted record keeps");
    await Assert.That(among).IsEquivalentTo([streamId]);
    await Assert.That((archived!.Model.Status, archived.Model.Priority)).IsEqualTo(("closed", 4));
  }

  // A Split model's rows are detached once hydrated, so the context holds one only while a write of it is pending. The
  // store's reads of a stream's live record let go of that stream's held, unchanged live row only: a pending row of another
  // stream, or a pending deleted record of the same stream, is neither it nor let go.
  [Test]
  public async Task TheStoresLiveReads_PassOverAHeldRowOfAnotherStream_AndAHeldDeletedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = "open", Priority = 2 });
    await _runAsync(eventStore, streamId, null, expectedEvents: 1);

    foreach (var read in new[] { "by stream", "batched" }) {
      await using var context = CreateDbContext();
      var set = context.Set<PerspectiveRow<SplitReloadModel>>();
      set.Add(_pendingRow(Guid.CreateVersion7(), deletedId: null));
      set.Add(_pendingRow(streamId, deletedId: Guid.CreateVersion7()));
      IPerspectiveStore<SplitReloadModel> store = new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME);

      var status = read == "by stream"
        ? (await store.GetByStreamIdAsync(streamId))!.Status
        : (await store.ReadForApplyManyAsync([streamId]))![streamId].Model!.Status;

      await Assert.That(status).IsEqualTo("open").Because($"the {read} read reads the stored live record");
      await Assert.That(set.Local.Count(r => context.Entry(r).State == EntityState.Added)).IsEqualTo(2)
        .Because("the pending rows are not the live row it lets go of");
    }
  }

  private static PerspectiveRow<SplitReloadModel> _pendingRow(Guid id, Guid? deletedId) => new() {
    Id = id,
    Data = new SplitReloadModel { Status = "pending", Priority = 1 },
    Metadata = new PerspectiveMetadata { EventType = "Pending", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UnixEpoch },
    Scope = new PerspectiveScope(),
    CreatedAt = DateTime.UnixEpoch,
    UpdatedAt = DateTime.UnixEpoch,
    Version = 1,
    DeletedId = deletedId,
    DeletedAt = deletedId is null ? null : DateTimeOffset.UnixEpoch,
  };

  private async Task _executeAsync(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<Guid> _seedAsync(string status, int priority) {
    var streamId = Guid.CreateVersion7();
    var eventStore = new InMemoryEventStore();
    await _appendAsync(eventStore, streamId, new SplitReloadStatusSetEvent { StreamId = streamId, Status = status, Priority = priority });
    await _runAsync(eventStore, streamId, null, expectedEvents: 1);
    return streamId;
  }

  [Test]
  public async Task GetByStreamIdAsync_AMissingRow_IsNullAsync() {
    await using var context = CreateDbContext();

    var model = await new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME).GetByStreamIdAsync(Guid.CreateVersion7());

    await Assert.That(model).IsNull();
  }

  [Test]
  public async Task GetByStreamIdAsync_ARowTheContextHoldsUnchanged_IsReadAfreshAsync() {
    var streamId = await _seedAsync("held", 5);
    await using var context = CreateDbContext();
    // A plain tracked read holds the row as its document has it, without the promoted fields.
    var held = await context.Set<PerspectiveRow<SplitReloadModel>>().SingleAsync(r => r.Id == streamId);
    await Assert.That(held.Data.Status).IsNotEqualTo("held");

    var model = await new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME).GetByStreamIdAsync(streamId);

    await Assert.That(model!.Status).IsEqualTo("held")
      .Because("the held instance is let go, so the read materializes the row and its columns");
    await Assert.That(model.Priority).IsEqualTo(5);
    await Assert.That(context.ChangeTracker.Entries().Count()).IsEqualTo(0);
  }

  [Test]
  public async Task GetByStreamIdAsync_ARowHeldWithAPendingChange_StaysTrackedForItsWriteAsync() {
    var streamId = await _seedAsync("pending", 2);
    await using var context = CreateDbContext();
    var held = await context.Set<PerspectiveRow<SplitReloadModel>>().SingleAsync(r => r.Id == streamId);
    context.Entry(held).State = EntityState.Modified;

    var model = await new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME).GetByStreamIdAsync(streamId);

    await Assert.That(model).IsSameReferenceAs(held.Data)
      .Because("a row with a pending change is returned as the context holds it");
    await Assert.That(context.Entry(held).State).IsEqualTo(EntityState.Modified)
      .Because("the load must not drop a write the context has yet to save");
  }

  [Test]
  public async Task GetByStreamIdAsync_OnAContextThatHydratesAsItTracks_ReturnsThatHydrationAsync() {
    var streamId = await _seedAsync("lens", 9);
    // A context a lens has read through carries a hydrator that copies the columns and detaches the row as
    // it is tracked, before the store sees it. This registers the one the generated code does for the model.
    SplitModeChangeTrackerHydrator.Register(typeof(PerspectiveRow<SplitReloadModel>), entry => {
      var row = (PerspectiveRow<SplitReloadModel>)entry.Entity;
      row.Data.Status = (string?)entry.Property("status").CurrentValue;
      row.Data.Priority = (int)entry.Property("priority").CurrentValue!;
      entry.State = EntityState.Detached;
    });
    await using var context = CreateDbContext();
    SplitModeChangeTrackerHydrator.EnsureHooked(context);

    var model = await new EFCorePostgresPerspectiveStore<SplitReloadModel>(context, TABLE_NAME).GetByStreamIdAsync(streamId);

    await Assert.That(model!.Status).IsEqualTo("lens");
    await Assert.That(model.Priority).IsEqualTo(9);
    await Assert.That(context.ChangeTracker.Entries().Count()).IsEqualTo(0);
  }
}
