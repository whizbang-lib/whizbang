// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Data.Postgres.Tests.StorageChangeSaves;

/// <summary>What this service's handler did with one change, by provider id: how often it ran, as whom, and whether it is made to fail.</summary>
internal sealed class StorageHandlingProbe {
  private static readonly ConcurrentDictionary<string, StorageHandlingProbe> _probes = new(StringComparer.Ordinal);
  private readonly TaskCompletionSource _ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private int _runs;

  public static StorageHandlingProbe Of(string providerEventId) => _probes.GetOrAdd(providerEventId, static _ => new StorageHandlingProbe());

  /// <summary>How many times the handler ran.</summary>
  public int Runs => Volatile.Read(ref _runs);

  /// <summary>Completes when the handler first ran without failing.</summary>
  public Task Ran => _ran.Task;

  /// <summary>Whether every run fails.</summary>
  public bool Fails { get; set; }

  /// <summary>The tenant the handler's context named.</summary>
  public string? Tenant { get; private set; }

  public void Run() {
    Interlocked.Increment(ref _runs);
    Tenant = ScopeContextAccessor.CurrentContext?.Scope.TenantId;
    if (Fails) {
      throw new InvalidOperationException("this handler always fails");
    }
    _ran.TrySetResult();
  }
}

/// <summary>
/// A service's own handlers of a storage change (#3241), on a whole host with its workers: they run from the service's
/// inbox after the save, once per event however many instances run and whether or not the event also comes back from a
/// transport, and one that fails is retried and dead-lettered by itself. Shared by both Postgres drivers.
/// </summary>
/// <remarks>Every wait is on the handler itself or on the database's own state; the token only bounds one that never comes.</remarks>
internal static class StorageChangeHandlingScenarios {
  /// <summary>With no transport: the handler runs once, as the system, and what it emits is stored once.</summary>
  public static async Task AHandler_RunsOnce_FromTheInboxAsync(IHost host, string connectionString, CancellationToken ct) {
    var id = "handled-" + Guid.CreateVersion7().ToString("N");
    await _startAsync(host, ct);

    var pass = await StorageChangeSaveScenarios.SaveAsync(host.Services, [id], ct);
    await StorageHandlingProbe.Of(id).Ran.WaitAsync(ct);
    await _untilTheInboxIsDoneAsync(connectionString, id, ct);

    await Assert.That(pass.Dispatched).IsEqualTo(1);
    await Assert.That(StorageHandlingProbe.Of(id).Runs).IsEqualTo(1);
    await Assert.That(StorageHandlingProbe.Of(id).Tenant).IsEqualTo("*").Because("strict message security accepts the handling, as the system's");
    await Assert.That(await _scalarAsync(connectionString, "SELECT count(*) FROM wh_event_store WHERE event_type LIKE '%StorageObjectCreated%'", id, ct))
      .IsEqualTo(1).Because("the inbox copy is the event already stored, not another");
    await host.StopAsync(CancellationToken.None);
  }

  /// <summary>One change's handler always fails: its batch is saved and acknowledged, the others are handled, and it alone is retried, then dead-lettered.</summary>
  public static async Task AFailingHandler_IsRetriedAndDeadLettered_AloneAsync(IHost host, string connectionString, CancellationToken ct) {
    var run = Guid.CreateVersion7().ToString("N");
    var (before, failing, after) = ("before-" + run, "failing-" + run, "after-" + run);
    StorageHandlingProbe.Of(failing).Fails = true;
    await _startAsync(host, ct);

    var pass = await StorageChangeSaveScenarios.SaveAsync(host.Services, [before, failing, after], ct);
    await Task.WhenAll(StorageHandlingProbe.Of(before).Ran, StorageHandlingProbe.Of(after).Ran).WaitAsync(ct);
    for (var attempt = 1; attempt <= MAX_ATTEMPTS; attempt++) {
      await _untilAsync(connectionString, $"""
        SELECT EXISTS (SELECT 1 FROM wh_inbox i JOIN wh_inbox_state s ON s.message_id = i.message_id
                       WHERE i.event_data::text LIKE @id AND s.error IS NOT NULL AND s.scheduled_for > now() AND s.attempts = {attempt})
        """, failing, ct);
      await _executeAsync(connectionString,
        "UPDATE wh_inbox_state SET scheduled_for = now() - interval '1 second' WHERE message_id IN (SELECT message_id FROM wh_inbox WHERE event_data::text LIKE @id)", failing, ct);
    }
    await _untilAsync(connectionString, "SELECT EXISTS (SELECT 1 FROM wh_dead_letters WHERE source_table = 'wh_inbox' AND envelope::text LIKE @id)", failing, ct);

    await Assert.That(pass.Dispatched).IsEqualTo(3).Because("a handler that fails never holds back the save");
    // At least: a failed row leaves the worker's memory before its failure is stored, and a drain in between fetches it
    // again under the same attempt. The attempts are what the bound counts.
    await Assert.That(StorageHandlingProbe.Of(failing).Runs).IsGreaterThanOrEqualTo(MAX_ATTEMPTS);
    await Assert.That(await _scalarAsync(connectionString,
      "SELECT max(attempts_when_dlq)::bigint FROM wh_dead_letters WHERE source_table = 'wh_inbox' AND envelope::text LIKE @id", failing, ct)).IsEqualTo(MAX_ATTEMPTS + 1);
    await Assert.That(StorageHandlingProbe.Of(before).Runs).IsEqualTo(1);
    await Assert.That(StorageHandlingProbe.Of(after).Runs).IsEqualTo(1);
    await host.StopAsync(CancellationToken.None);
  }

  /// <summary>The service stopped right after the save: the handler runs when an instance next starts.</summary>
  public static async Task AServiceThatStoppedAfterTheSave_HandlesTheChangeWhenItStartsAsync(
      IServiceProvider noWorkers, IHost host, string connectionString, CancellationToken ct) {
    var id = "stopped-" + Guid.CreateVersion7().ToString("N");

    await StorageChangeSaveScenarios.SaveAsync(noWorkers, [id], ct);
    var runsBeforeTheStart = StorageHandlingProbe.Of(id).Runs;
    await _startAsync(host, ct);
    await StorageHandlingProbe.Of(id).Ran.WaitAsync(ct);
    await _untilTheInboxIsDoneAsync(connectionString, id, ct);

    await Assert.That(runsBeforeTheStart).IsEqualTo(0);
    await Assert.That(StorageHandlingProbe.Of(id).Runs).IsEqualTo(1);
    await host.StopAsync(CancellationToken.None);
  }

  /// <summary>Several instances of one service: each change is handled by one of them, once.</summary>
  public static async Task SeveralInstances_HandleEachChangeOnceAsync(IReadOnlyList<IHost> instances, string connectionString, CancellationToken ct) {
    var run = Guid.CreateVersion7().ToString("N");
    var ids = Enumerable.Range(0, 20).Select(n => $"fleet-{n}-{run}").ToArray();
    foreach (var instance in instances) {
      await _startAsync(instance, ct);
    }

    await Task.WhenAll(ids.Chunk(5).Select((chunk, n) => StorageChangeSaveScenarios.SaveAsync(instances[n % instances.Count].Services, chunk, ct)));
    foreach (var id in ids) {
      await StorageHandlingProbe.Of(id).Ran.WaitAsync(ct);
      await _untilTheInboxIsDoneAsync(connectionString, id, ct);
    }

    await Assert.That(ids.Select(id => StorageHandlingProbe.Of(id).Runs).All(static runs => runs == 1)).IsTrue();
    foreach (var instance in instances) {
      await instance.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>The event is published to a topic this service itself receives: it comes back, and is not handled again.</summary>
  public static async Task AnEventThatComesBackFromTheTransport_IsNotHandledAgainAsync(IHost host, string connectionString, CancellationToken ct) {
    var id = "echo-" + Guid.CreateVersion7().ToString("N");
    await _startAsync(host, ct);

    await StorageChangeSaveScenarios.SaveAsync(host.Services, [id], ct);
    // The second arrival of the event's message id, counted by the store: the copy that came back.
    await _untilAsync(connectionString, """
      SELECT EXISTS (SELECT 1 FROM wh_message_deduplication d JOIN wh_event_store e ON e.event_id = d.message_id
                     WHERE d.observation_count >= 2 AND e.event_type LIKE '%StorageObjectCreated%')
      """, id, ct);
    await StorageHandlingProbe.Of(id).Ran.WaitAsync(ct);
    await _untilTheInboxIsDoneAsync(connectionString, id, ct);

    await Assert.That(StorageHandlingProbe.Of(id).Runs).IsEqualTo(1);
    await host.StopAsync(CancellationToken.None);
  }

  /// <summary>How many attempts the hosts these scenarios run allow an inbox message.</summary>
  public const int MAX_ATTEMPTS = 2;

  private static async Task _startAsync(IHost host, CancellationToken ct) {
    await host.StartAsync(ct);
    await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(ct);
  }

  /// <summary>Waits until no inbox row of the change is left.</summary>
  private static Task _untilTheInboxIsDoneAsync(string connectionString, string id, CancellationToken ct) =>
    _untilAsync(connectionString, "SELECT NOT EXISTS (SELECT 1 FROM wh_inbox WHERE event_data::text LIKE @id)", id, ct);

  // The signal is the database's own state; the token only bounds a wait that never comes.
  private static async Task _untilAsync(string connectionString, string sql, string id, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(nameof(id), "%" + id + "%");
    while (!(bool)(await command.ExecuteScalarAsync(ct))!) {
      await Task.Yield();
    }
  }

  private static async Task<long> _scalarAsync(string connectionString, string sql, string id, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(nameof(id), "%" + id + "%");
    return (long)(await command.ExecuteScalarAsync(ct))!;
  }

  private static async Task _executeAsync(string connectionString, string sql, string id, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(nameof(id), "%" + id + "%");
    await command.ExecuteNonQueryAsync(ct);
  }
}
