// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Sqlite;

namespace Whizbang.NativeAot.Integration.Tests.Sqlite;

/// <summary>A note added to a stream.</summary>
public sealed record NativeNoteAdded([property: StreamId] Guid NoteId, string Text) : IEvent;

/// <summary>
/// The Dapper SQLite driver under native AOT (#3150): its event store, sequence provider and request/response store,
/// each statement a plain ADO.NET command (no Dapper runtime mapper, which native AOT cannot run), on a database file
/// of the test's own whose schema the driver applied (#3181).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteSequenceProvider.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteRequestResponseStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DbStatement.cs</code-under-test>
public sealed class SqliteStoreTests : IAsyncDisposable {
  private readonly string _path = Path.Combine(Path.GetTempPath(), "native_" + Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture) + ".db");

  private async Task<IDbConnectionFactory> _databaseAsync(CancellationToken cancellationToken) {
    var connectionString = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;
    var factory = new SqliteConnectionFactory(connectionString);
    // The driver's own schema (#3181), as a host applies it.
    await new SqliteSchemaInitializer(factory).InitializeSchemaAsync(cancellationToken);
    return factory;
  }

  [Test]
  public async Task Events_AreAppended_AndReadBackBySequenceAndByEventIdAsync(CancellationToken cancellationToken) {
    var store = new DapperSqliteEventStore(
      await _databaseAsync(cancellationToken), JsonContextRegistry.CreateCombinedOptions(), new PolicyEngine());
    var streamId = Guid.CreateVersion7();

    await store.AppendAsync(streamId, new NativeNoteAdded(streamId, "first"), cancellationToken);
    await store.AppendAsync(streamId, new NativeNoteAdded(streamId, "second"), cancellationToken);

    var bySequence = await store.ReadAsync<NativeNoteAdded>(streamId, fromSequence: 0, cancellationToken).ToListAsync(cancellationToken);
    await Assert.That(string.Join(",", bySequence.Select(e => e.Payload.Text))).IsEqualTo("first,second");
    await Assert.That(await store.GetLastSequenceAsync(streamId, cancellationToken)).IsEqualTo(2L);

    var afterFirst = await store.ReadAsync<NativeNoteAdded>(streamId, bySequence[0].MessageId.Value, cancellationToken).ToListAsync(cancellationToken);
    await Assert.That(string.Join(",", afterFirst.Select(e => e.Payload.Text))).IsEqualTo("second");
  }

  [Test]
  public async Task Sequences_AreIssued_Read_AndResetAsync(CancellationToken cancellationToken) {
    var provider = new DapperSqliteSequenceProvider(await _databaseAsync(cancellationToken));

    await Assert.That(await provider.GetCurrentAsync("native", cancellationToken)).IsEqualTo(-1L);
    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(0L);
    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(1L);
    await Assert.That(await provider.GetCurrentAsync("native", cancellationToken)).IsEqualTo(1L);

    await provider.ResetAsync("native", 10, cancellationToken);

    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(10L);
  }

  [Test]
  public async Task AResponse_IsSaved_AndReceivedByTheWaitingRequestAsync(CancellationToken cancellationToken) {
    var store = new DapperSqliteRequestResponseStore(await _databaseAsync(cancellationToken), JsonContextRegistry.CreateCombinedOptions());
    var correlationId = CorrelationId.New();
    var noteId = Guid.CreateVersion7();

    await store.SaveRequestAsync(correlationId, MessageId.New(), TimeSpan.FromMinutes(5), cancellationToken);
    await store.SaveResponseAsync(correlationId, new MessageEnvelope<NativeNoteAdded>(MessageId.New(), new NativeNoteAdded(noteId, "answer"), []), cancellationToken);
    var response = await store.WaitForResponseAsync<NativeNoteAdded>(correlationId, cancellationToken);
    await store.CleanupExpiredAsync(cancellationToken);

    await Assert.That(response).IsNotNull();
    await Assert.That(response!.Payload).IsEqualTo(new NativeNoteAdded(noteId, "answer"));
  }

  public ValueTask DisposeAsync() {
    File.Delete(_path);
    return ValueTask.CompletedTask;
  }
}
