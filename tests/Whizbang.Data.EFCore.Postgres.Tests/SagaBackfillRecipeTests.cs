// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The backfill recipe for saga runs that finished before the closing-the-books release (#2696). Such a run has no closed
/// marker, so the bookkeeping gate never reclaims it, by design; the recipe is the stream end-of-life policy with an idle
/// threshold longer than the longest declared <c>AbandonAfter</c>. An open run appends at least once per
/// <c>AbandonAfter</c> (its initiation, then its abandonment at the deadline), so it is never idle that long, while a run
/// that finished before the release has been idle since it finished.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#backfill-runs-finished-before-the-release</docs>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class SagaBackfillRecipeTests : EFCoreTestBase {
  // A generated saga's stream is typed by its first event, the saga's InitiatedEvent, without its assembly.
  private const string SAGA_STREAM_TYPE = "Acme.Sagas.ImportCatalogSaga+InitiatedEvent";
  private static readonly DateTimeOffset _now = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

  // The longest AbandonAfter any saga of the application declares.
  private static readonly TimeSpan _longestAbandonAfter = TimeSpan.FromDays(2);

  // The recipe: idle for longer than the longest AbandonAfter, plus a day of margin; archived, so the run stays readable.
  private static readonly TimeSpan _recipeIdleTtl = _longestAbandonAfter + TimeSpan.FromDays(1);

  /// <summary>
  /// With the recipe's policy, a run that finished before the release (idle for weeks) is archived, and an open run whose
  /// newest append is as old as the longest <c>AbandonAfter</c> (the most an open run can be idle) is left alone.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#backfill-runs-finished-before-the-release</docs>
  /// <docs>fundamentals/sagas/closing-the-books#design-backfill-by-idle-policy</docs>
  [Test]
  public async Task IdleTtlPolicy_ReclaimsARunFinishedBeforeTheRelease_AndLeavesAnOpenRunAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var finishedBeforeTheRelease = await _sagaStreamAsync(conn, events: 3, lastAppendedAt: _now - TimeSpan.FromDays(30));
    var open = await _sagaStreamAsync(conn, events: 1, lastAppendedAt: _now - _longestAbandonAfter);
    var lifecycle = new StreamLifecycleOptions { Enabled = true };
    lifecycle.Types[SAGA_STREAM_TYPE] = new StreamTypeLifecycleOptions { IdleTtl = _recipeIdleTtl, Action = StreamLifecycleAction.Archive };
    var step = new StreamDispositionStep(new FakeTimeProvider(_now), NullLogger<StreamDispositionStep>.Instance);

    await step.RunAsync(_services(lifecycle), CancellationToken.None);

    await Assert.That(await _stateAsync(conn, finishedBeforeTheRelease)).IsEqualTo("Archived")
      .Because("a run that finished before the release has no closed marker, and the idle policy is what reclaims it");
    await Assert.That(await _stateAsync(conn, open)).IsEqualTo("Active")
      .Because("an open run appends at least once per AbandonAfter, so an idle threshold longer than it never catches one");
    await Assert.That(_recipeIdleTtl).IsGreaterThan(_longestAbandonAfter)
      .Because("the recipe's rule: the idle threshold is longer than the longest declared AbandonAfter");
  }

  // =================================================================================================

  private IServiceProvider _services(StreamLifecycleOptions lifecycle) =>
    new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(new PostgresStreamDispositionLedger(
        new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null)))
      .AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext ctx) {
    var connection = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (connection.State != ConnectionState.Open) {
      await connection.OpenAsync();
    }
    return connection;
  }

  // A saga stream of `events` Sourced events through the emit chain, its newest append recorded in the hour of `lastAppendedAt`.
  private static async Task<Guid> _sagaStreamAsync(NpgsqlConnection connection, int events, DateTimeOffset lastAppendedAt) {
    var stream = Guid.CreateVersion7();
    var messages = string.Join(",", Enumerable.Range(0, events).Select(_ => {
      var eventId = Guid.CreateVersion7();
      return $$"""
        {
          "MessageId": "{{eventId}}", "Destination": "out", "MessageType": "{{SAGA_STREAM_TYPE}}, Acme.Sagas", "EnvelopeType": null,
          "Envelope": {"Payload": {"SagaName": "ImportCatalog"}, "MessageId": "{{eventId}}", "Hops": []},
          "Metadata": null, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
        }
        """;
    }));
    var request = $$"""
      {
        "instance_id": "{{Guid.CreateVersion7()}}", "service_name": "test", "host_name": "h", "process_id": 1,
        "new_outbox_messages": [{{messages}}]
      }
      """;
    await _executeAsync(connection, "SELECT commit_handler_result(@req::jsonb)", ("req", request));
    await _executeAsync(connection, "UPDATE wh_stream_lifecycle SET last_appended_bucket = date_trunc('hour', @b, 'UTC') WHERE stream_id = @s",
      ("b", lastAppendedAt), ("s", stream));
    return stream;
  }

  private static async Task<string> _stateAsync(NpgsqlConnection connection, Guid stream) {
    await using var c = connection.CreateCommand();
    c.CommandText = "SELECT state FROM wh_stream_lifecycle WHERE stream_id = @s";
    c.Parameters.AddWithValue("s", stream);
    return (string)(await c.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var c = connection.CreateCommand();
    c.CommandText = sql;
    foreach (var (name, value) in parameters) {
      c.Parameters.AddWithValue(name, value);
    }
    _ = await c.ExecuteNonQueryAsync();
  }
}
