// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Sqlite;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Tests;

/// <summary>
/// The form the SQLite stores write identifiers and instants in. A database the stores wrote through Dapper is read and
/// compared by these columns as text, so the form a row is written in must not change when they run as plain commands
/// (#3150): Microsoft.Data.Sqlite's own text forms, an identifier upper case with hyphens and an instant as
/// <c>yyyy-MM-dd HH:mm:ss.FFFFFFFzzz</c>. Dapper bound both by their own types, never through the SQLite type handlers.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteRequestResponseStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Sqlite/DapperSqliteSequenceProvider.cs</code-under-test>
public sealed class DapperSqliteStoredFormTests {
  private DapperTestBase _testBase = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
  }

  [After(Test)]
  public void Cleanup() => _testBase?.Cleanup();

  [Test]
  public async Task Append_WritesTheStreamIdAndTheInstantAsSqliteTextAsync() {
    var store = new DapperSqliteEventStore(_testBase.ConnectionFactory, new RefusingDbExecutor(), JsonOptionsHelper.CreateOptions(), new PolicyEngine());
    var streamId = Guid.CreateVersion7();

    await store.AppendAsync(streamId, new TestEvent { StreamId = streamId, Payload = "stored" });

    var (idType, id, atType, at) = await _readAsync("SELECT typeof(stream_id), stream_id, typeof(created_at), created_at FROM whizbang_event_store");
    await Assert.That(idType).IsEqualTo("text");
    await Assert.That(id).IsEqualTo(streamId.ToString().ToUpperInvariant());
    await Assert.That(atType).IsEqualTo("text");
    await Assert.That(_isSqliteText(at)).IsTrue().Because($"'{at}' is written as SQLite text");
  }

  [Test]
  public async Task SaveRequest_WritesItsIdAndItsExpiryAsSqliteTextAsync() {
    var store = new DapperSqliteRequestResponseStore(_testBase.ConnectionFactory, new RefusingDbExecutor(), JsonOptionsHelper.CreateOptions());
    var correlationId = CorrelationId.New();

    await store.SaveRequestAsync(correlationId, MessageId.New(), TimeSpan.FromMinutes(5));

    var (idType, id, atType, at) = await _readAsync("SELECT typeof(correlation_id), correlation_id, typeof(expires_at), expires_at FROM whizbang_request_response");
    await Assert.That(idType).IsEqualTo("text");
    await Assert.That(id).IsEqualTo(correlationId.Value.ToString().ToUpperInvariant());
    await Assert.That(atType).IsEqualTo("text");
    await Assert.That(_isSqliteText(at)).IsTrue().Because($"'{at}' is written as SQLite text, which the cleanup compares as text");
  }

  [Test]
  public async Task GetNext_WritesItsInstantAsSqliteTextAsync() {
    var provider = new DapperSqliteSequenceProvider(_testBase.ConnectionFactory, new RefusingDbExecutor());

    await provider.GetNextAsync("stored-form");

    var (_, _, atType, at) = await _readAsync("SELECT 'text', sequence_key, typeof(last_updated_at), last_updated_at FROM whizbang_sequences");
    await Assert.That(atType).IsEqualTo("text");
    await Assert.That(_isSqliteText(at)).IsTrue().Because($"'{at}' is written as SQLite text");
  }

  private static bool _isSqliteText(string value) =>
    DateTimeOffset.TryParseExact(value, SQLITE_INSTANT, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
    && parsed.ToString(SQLITE_INSTANT, CultureInfo.InvariantCulture) == value;

  /// <summary>The text form Microsoft.Data.Sqlite writes an instant in.</summary>
  private const string SQLITE_INSTANT = "yyyy-MM-dd HH:mm:ss.FFFFFFFzzz";

  private async Task<(string IdType, string Id, string AtType, string At)> _readAsync(string sql) {
    await using var command = _testBase.Connection.CreateCommand();
    command.CommandText = sql;
    await using var reader = await command.ExecuteReaderAsync();
    await Assert.That(await reader.ReadAsync()).IsTrue();
    return (reader.GetString(0), reader.GetValue(1) is byte[] bytes ? Convert.ToHexString(bytes) : reader.GetString(1), reader.GetString(2), reader.GetString(3));
  }

  private sealed class TestFixture : DapperTestBase;
}
