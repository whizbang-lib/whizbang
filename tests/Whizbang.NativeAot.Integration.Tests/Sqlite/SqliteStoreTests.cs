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
/// of the test's own. The stores are given an executor that refuses every call, so a statement that still reached
/// <see cref="IDbExecutor"/> fails here rather than in a native consumer.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteSequenceProvider.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteRequestResponseStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/DbStatement.cs</code-under-test>
public sealed class SqliteStoreTests : IAsyncDisposable {
  private const string SCHEMA = """
    CREATE TABLE whizbang_event_store (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      stream_id TEXT NOT NULL,
      sequence_number INTEGER NOT NULL,
      envelope TEXT NOT NULL,
      created_at TEXT NOT NULL DEFAULT (datetime('now')),
      CONSTRAINT uq_whizbang_event_store_stream_sequence UNIQUE (stream_id, sequence_number));
    CREATE TABLE whizbang_request_response (
      correlation_id TEXT PRIMARY KEY,
      request_id TEXT NOT NULL,
      response_envelope TEXT NULL,
      expires_at TEXT NOT NULL,
      created_at TEXT NOT NULL DEFAULT (datetime('now')));
    CREATE TABLE whizbang_sequences (
      sequence_key TEXT PRIMARY KEY,
      current_value INTEGER NOT NULL DEFAULT 0,
      last_updated_at TEXT NOT NULL DEFAULT (datetime('now')));
    """;

  private readonly string _path = Path.Combine(Path.GetTempPath(), "native_" + Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture) + ".db");

  private async Task<IDbConnectionFactory> _databaseAsync(CancellationToken cancellationToken) {
    var connectionString = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;
    await using var connection = new SqliteConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = SCHEMA;
    await command.ExecuteNonQueryAsync(cancellationToken);
    return new SqliteConnectionFactory(connectionString);
  }

  [Test]
  public async Task Events_AreAppended_AndReadBackBySequenceAndByEventIdAsync(CancellationToken cancellationToken) {
    var store = new DapperSqliteEventStore(
      await _databaseAsync(cancellationToken), new RefusingDbExecutor(), JsonContextRegistry.CreateCombinedOptions(), new PolicyEngine());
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
    var provider = new DapperSqliteSequenceProvider(await _databaseAsync(cancellationToken), new RefusingDbExecutor());

    await Assert.That(await provider.GetCurrentAsync("native", cancellationToken)).IsEqualTo(-1L);
    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(0L);
    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(1L);
    await Assert.That(await provider.GetCurrentAsync("native", cancellationToken)).IsEqualTo(1L);

    await provider.ResetAsync("native", 10, cancellationToken);

    await Assert.That(await provider.GetNextAsync("native", cancellationToken)).IsEqualTo(10L);
  }

  [Test]
  public async Task AResponse_IsSaved_AndReceivedByTheWaitingRequestAsync(CancellationToken cancellationToken) {
    var store = new DapperSqliteRequestResponseStore(await _databaseAsync(cancellationToken), new RefusingDbExecutor(), JsonContextRegistry.CreateCombinedOptions());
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

  /// <summary>An executor that refuses every call: the stores must not reach it.</summary>
  private sealed class RefusingDbExecutor : IDbExecutor {
    private const string MESSAGE = "A SQLite store reached IDbExecutor, whose reflection-mapped calls native AOT cannot run (#3150).";

    public Task<IReadOnlyList<T>> QueryAsync<T>(System.Data.IDbConnection connection, string sql, object? param = null, System.Data.IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException(MESSAGE);

    public Task<T?> QuerySingleOrDefaultAsync<T>(System.Data.IDbConnection connection, string sql, object? param = null, System.Data.IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException(MESSAGE);

    public Task<int> ExecuteAsync(System.Data.IDbConnection connection, string sql, object? param = null, System.Data.IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException(MESSAGE);

    public Task<T?> ExecuteScalarAsync<T>(System.Data.IDbConnection connection, string sql, object? param = null, System.Data.IDbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException(MESSAGE);
  }
}
