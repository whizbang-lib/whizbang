// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.Temporal;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.Tests.StorageChangeSaves;
using Whizbang.Testing.StorageChanges;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.StorageChanges;

/// <summary>
/// #3241 on a whole host with its workers: a polled source gets its schedule from the start of the service, the schedule's
/// tick reaches the built-in receptor through the outbox, and the source's changes are dispatched and handled. A service
/// that no longer configures the source cancels its schedule. Nothing here calls the poller, the receptor or the claim.
/// </summary>
/// <remarks>
/// Every wait is on the database's own state or on the poller's signal; the token only bounds one that never comes. The
/// schedule is made due on the database's clock, which is the one that fires it.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangePollScheduler.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/StorageChanges/StorageChangePollDueReceptor.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
[Category("Shard2")]
public class StorageChangePollScheduleTests : EFCoreTestBase {
  private const string KEY = "wh-storage-change-poll:feed";

  private IHost _host(InMemoryStorageChangeSource? source) {
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = ConnectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang().WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    if (source is not null) {
      builder.Services.AddSingleton<IStorageChangeSource>(source);
      builder.Services.AddWhizbangStorageChanges(static o => o.Watches["all"] = new StorageChangeWatch());
    }
    builder.Services.AddReceptors();
    builder.Services.AddWhizbangDispatcher();
    return builder.Build();
  }

  private static InMemoryStorageChangeSource _feed() =>
    new("feed", capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable);

  private static async Task _startAsync(IHost host, CancellationToken ct) {
    await host.StartAsync(ct);
    await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(ct);
  }

  [Test]
  public async Task AScheduledTick_ReadsTheSource_AndItsChangesAreHandledAsync(CancellationToken cancellationToken) {
    var source = _feed();
    var id = source.Record(StorageChangeKind.ObjectCreated, "uploads", Guid.CreateVersion7().ToString("N")).ProviderEventId;
    using var host = _host(source);
    var polled = new TaskCompletionSource<StorageChangePoll>(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Services.GetRequiredService<StorageChangePoller>().Polled += poll => polled.TrySetResult(poll);

    await _startAsync(host, cancellationToken);
    await _untilAsync($"SELECT EXISTS (SELECT 1 FROM wh_schedules WHERE schedule_key = '{KEY}')", cancellationToken);
    var schedule = await _rowAsync($"""
      SELECT interval_ms::text || '|' || skip_while_pending::text || '|' || run_retention_ms::text || '|' || (next_fire_at > now())::text
      FROM wh_schedules WHERE schedule_key = '{KEY}'
      """, cancellationToken);
    await _executeAsync($"UPDATE wh_schedules SET next_fire_at = now() - interval '1 second' WHERE schedule_key = '{KEY}'", cancellationToken);
    host.Services.GetRequiredService<ScheduleWorker>().RequestImmediateRun();
    var poll = await polled.Task.WaitAsync(cancellationToken);
    await StorageHandlingProbe.Of(id).Ran.WaitAsync(cancellationToken);
    // The tick is done with: its outbox row goes once its delivery completed.
    await _untilAsync("SELECT NOT EXISTS (SELECT 1 FROM wh_outbox WHERE message_type LIKE '%StorageChangePollDue%')", cancellationToken);
    var tick = await _rowAsync("SELECT count(*)::text || '|' || min(flags)::text FROM wh_event_store WHERE event_type LIKE '%StorageChangePollDue%'", cancellationToken);
    await host.StopAsync(CancellationToken.None);

    await Assert.That(schedule).IsEqualTo("60000|true|5184000000|true").Because("every 60 seconds, one tick at a time, its runs kept 60 days");
    await Assert.That(poll.Outcome).IsEqualTo(StorageChangePollOutcome.CaughtUp);
    await Assert.That(poll.Dispatched).IsEqualTo(1);
    await Assert.That(StorageHandlingProbe.Of(id).Runs).IsEqualTo(1);
    await Assert.That(tick).IsEqualTo("1|" + ((int)Whizbang.Core.Messaging.EventFlags.Ephemeral).ToString(System.Globalization.CultureInfo.InvariantCulture))
      .Because("the tick is stored ephemeral, so its body is removed once handled");
  }

  [Test]
  public async Task AServiceThatNoLongerConfiguresTheSource_CancelsItsSchedule_AndOneThatDoesAgainArmsItAsync(CancellationToken cancellationToken) {
    using (var before = _host(_feed())) {
      await _startAsync(before, cancellationToken);
      await _untilAsync($"SELECT EXISTS (SELECT 1 FROM wh_schedules WHERE schedule_key = '{KEY}' AND status = 0)", cancellationToken);
      await before.StopAsync(CancellationToken.None);
    }

    using (var without = _host(source: null)) {
      await _startAsync(without, cancellationToken);
      await _untilAsync($"SELECT status = 3 FROM wh_schedules WHERE schedule_key = '{KEY}'", cancellationToken);
      await without.StopAsync(CancellationToken.None);
    }

    using var again = _host(_feed());
    await _startAsync(again, cancellationToken);
    await _untilAsync($"SELECT status = 0 FROM wh_schedules WHERE schedule_key = '{KEY}'", cancellationToken);
    await Assert.That((await again.Services.GetRequiredService<IScheduleManager>()
      .FindByEventTypeAsync(StorageChangePollDue.PinnedTypeId, cancellationToken)).Single().Key).IsEqualTo(KEY);
    await again.StopAsync(CancellationToken.None);
  }

  // The signal is the database's own state; the token only bounds a wait that never comes.
  private async Task _untilAsync(string sql, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    while (await command.ExecuteScalarAsync(ct) is not true) {
      await Task.Yield();
    }
  }

  private async Task<string> _rowAsync(string sql, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    return (string)(await command.ExecuteScalarAsync(ct))!;
  }

  private async Task _executeAsync(string sql, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(ct);
  }
}
