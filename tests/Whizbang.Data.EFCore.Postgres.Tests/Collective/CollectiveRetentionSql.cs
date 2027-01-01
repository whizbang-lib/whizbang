// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The rows the stamp-retention tests (#3028, phase 5) set up, written as the framework writes them: a collective event
/// on its stream, an apply record of it, a model key, a stamp, a snapshot with its marks, and a stream lifecycle row
/// whose archive was deleted.
/// </summary>
internal sealed class CollectiveRetentionSql(string connectionString) {
  /// <summary>The perspective the snapshots are written for.</summary>
  public const string PERSPECTIVE = "Tests.StampedPerspective";

  /// <summary>The model the stamps name.</summary>
  public const string MODEL = "Tests.StampedModel";

  /// <summary>The database, as the stores and steps reach it.</summary>
  public PostgresArchiveConnection Database() => new(async ct => {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  /// <summary>Opens a connection, as the stores take one.</summary>
  public async ValueTask<NpgsqlConnection> OpenConnectionAsync() => await OpenAsync();

  /// <summary>Opens a connection.</summary>
  public async Task<NpgsqlConnection> OpenAsync() {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Stores an event on <paramref name="stream"/> at <paramref name="version"/>; returns its id.</summary>
  public async Task<Guid> EventAsync(Guid stream, int version, bool archived = false) {
    var id = Guid.CreateVersion7();
    await ExecuteAsync(
      $"INSERT INTO {(archived ? "wh_event_archive" : "wh_event_store")} (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', @v)",
      ("e", id), ("s", stream), ("v", version));
    return id;
  }

  /// <summary>
  /// A stream of <paramref name="count"/> events stored as the outbox chain stores them (its lifecycle row included), with
  /// their commit sequences; the events in order.
  /// </summary>
  public async Task<(Guid Stream, Guid[] Ids)> SeedStreamAsync(int count) {
    var stream = Guid.CreateVersion7();
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToArray();
    foreach (var id in ids) {
      var request = $$"""
        {
          "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "Tests.Bonus, Tests", "EnvelopeType": null,
            "Envelope": {"Payload": {"Amount": 10}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": {"z": 1}, "Scope": {"t": "tenant-a"}, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await ExecuteAsync("SELECT commit_handler_result(@req::jsonb)", ("req", request));
    }
    await ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    return (stream, ids);
  }

  /// <summary>Archives <paramref name="stream"/> whole into the archive table.</summary>
  public Task ArchiveToTableAsync(Guid stream) =>
    ExecuteAsync("SELECT * FROM wh_archive_stream(@s, NULL, 'postgres-table:wh_event_archive')", ("s", stream));

  /// <summary>The model's key, registered on first use.</summary>
  public Task<int> ModelAsync(string model = MODEL) => ScalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", model));

  /// <summary>
  /// An apply record of <paramref name="collective"/>, as the batch statement writes it; returns its apply id.
  /// </summary>
  public Task<long> ApplyAsync(
      Guid collective, int model, bool stamped = true, bool completed = true, int ageDays = 0, long stamps = 0,
      string entryKey = "H.Bonus:M") =>
    ScalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, stamps) "
      + "VALUES (@e, @k, NULL, @c, NOW() - make_interval(days => @age), @s, 'tenant-a', @m, @n) RETURNING apply_id",
      ("e", collective), ("k", entryKey), ("c", completed), ("age", ageDays), ("s", stamped), ("m", model), ("n", stamps));

  /// <summary>A stamp of <paramref name="applyId"/> on <paramref name="row"/>; returns its seq.</summary>
  public Task<long> StampAsync(int model, Guid row, long applyId) =>
    ScalarAsync<long>(
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) "
      + "VALUES (@m, @r, @r, @a, gen_random_uuid()) RETURNING seq",
      ("m", model), ("r", row), ("a", applyId));

  /// <summary>
  /// A stamp of <paramref name="applyId"/> on <paramref name="row"/> kept beside the archive, as archiving its anchor's
  /// history leaves it (#3028 D4); returns its seq.
  /// </summary>
  public Task<long> ArchivedStampAsync(int model, Guid row, long applyId) =>
    ScalarAsync<long>(
      "INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq, anchor_event_id) "
      + "VALUES (@m, @r, @r, @a, nextval('wh_collective_stamp_seq'), gen_random_uuid()) RETURNING seq",
      ("m", model), ("r", row), ("a", applyId));

  /// <summary>The seqs of <paramref name="row"/>'s stamps kept beside the archive, in order.</summary>
  public async Task<IReadOnlyList<long>> ArchivedStampsOfAsync(Guid row) {
    await using var connection = await OpenAsync();
    await using var command = new NpgsqlCommand("SELECT seq FROM wh_collective_stamps_archive WHERE row_id = @r ORDER BY seq", connection);
    command.Parameters.AddWithValue("r", row);
    var seqs = new List<long>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      seqs.Add(reader.GetInt64(0));
    }
    return seqs;
  }

  /// <summary>The seqs of <paramref name="row"/>'s stamps, in order.</summary>
  public async Task<IReadOnlyList<long>> StampsOfAsync(Guid row) {
    await using var connection = await OpenAsync();
    await using var command = new NpgsqlCommand("SELECT seq FROM wh_collective_stamps WHERE row_id = @r ORDER BY seq", connection);
    command.Parameters.AddWithValue("r", row);
    var seqs = new List<long>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      seqs.Add(reader.GetInt64(0));
    }
    return seqs;
  }

  /// <summary>
  /// A snapshot of <paramref name="stream"/> at <paramref name="version"/>, with its stamp mark and, when an archive
  /// covers it, how far that archive reaches.
  /// </summary>
  public Task SnapshotAsync(
      Guid stream, int version, long? stampMark, long? archivedThrough = null, string perspective = PERSPECTIVE, bool tip = false) =>
    ExecuteAsync(
      "INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, "
      + "snapshot_version, stamp_mark, archived_through_version, is_tip) "
      + "VALUES (@s, @p, gen_random_uuid(), '{}'::jsonb, @v, @v, @mark, @through, @tip)",
      ("s", stream), ("p", perspective), ("v", version), ("mark", _nullable(stampMark)), ("through", _nullable(archivedThrough)),
      ("tip", tip));

  /// <summary>A lifecycle row of <paramref name="stream"/> whose archive was deleted (or, with false, one never archived).</summary>
  public Task LifecycleAsync(Guid stream, bool archiveDeleted = true) =>
    ExecuteAsync(
      "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, archive_deleted_at) "
      + "VALUES (@s, 'Tests.Account', NOW(), NOW(), 10, 'Active', CASE WHEN @deleted THEN NOW() END)",
      ("s", stream), ("deleted", archiveDeleted));

  /// <summary>Makes <c>_wh_collective_apply_awaits_return</c> answer true for <paramref name="applyId"/>, as phase 4's absences will.</summary>
  public Task AwaitedAsync(long applyId) =>
    ExecuteAsync(
      "CREATE OR REPLACE FUNCTION _wh_collective_apply_awaits_return(p_apply_id BIGINT, p_model_key INTEGER, p_event_id UUID) "
      + "RETURNS BOOLEAN AS $$ "
      + $"SELECT p_apply_id = {applyId.ToString(System.Globalization.CultureInfo.InvariantCulture)} $$ LANGUAGE sql STABLE");

  /// <summary>Runs a statement.</summary>
  public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    _bind(command, parameters);
    await command.ExecuteNonQueryAsync();
  }

  /// <summary>Reads one value.</summary>
  public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    _bind(command, parameters);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  private static object _nullable(long? value) => (object?)value ?? DBNull.Value;

  private static void _bind(NpgsqlCommand command, (string Name, object Value)[] parameters) {
    foreach (var (name, value) in parameters) {
      command.Parameters.Add(value is DBNull ? new NpgsqlParameter(name, NpgsqlDbType.Bigint) { Value = DBNull.Value } : new NpgsqlParameter(name, value));
    }
  }
}

/// <summary>
/// The perspective metrics over a meter factory of their own, and a reading of every value their instruments report now:
/// each counter's running total and each gauge's value, by instrument name and tag.
/// </summary>
internal sealed class CollectiveRetentionMeters : IDisposable {
  private readonly ServiceProvider _services;
  private readonly IMeterFactory _factory;

  public CollectiveRetentionMeters() {
    _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    _factory = _services.GetRequiredService<IMeterFactory>();
    Metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory: _factory));
  }

  /// <summary>The metrics.</summary>
  public PerspectiveMetrics Metrics { get; }

  /// <summary>The value an instrument reports now, summed over the series whose tags include <paramref name="tag"/>.</summary>
  public long Read(string instrument, KeyValuePair<string, object?>? tag = null) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (published, l) => {
        if (ReferenceEquals(published.Meter.Scope, _factory) && published.Name == instrument) {
          l.EnableMeasurementEvents(published);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      if (tag is not { } wanted || tags.ToArray().Any(t => t.Key == wanted.Key && Equals(t.Value, wanted.Value))) {
        total += value;
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }

  /// <inheritdoc />
  public void Dispose() => _services.Dispose();
}

/// <summary>A logger that keeps what was logged, level and message.</summary>
internal sealed class CollectiveRetentionLogger<T> : ILogger<T> {
  /// <summary>What was logged.</summary>
  public List<(LogLevel Level, string Message)> Entries { get; } = [];

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
    Entries.Add((logLevel, formatter(state, exception)));
}
