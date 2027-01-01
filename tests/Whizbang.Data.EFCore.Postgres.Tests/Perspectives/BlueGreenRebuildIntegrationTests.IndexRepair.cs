// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The repair of a perspective table whose key index a squeeze left with blank entries (#3442), with the real rebuilder:
/// the rows stored twice are resolved from the events, and a stream whose events are gone keeps both of its rows.
/// </summary>
public partial class BlueGreenRebuildIntegrationTests {
  /// <summary>
  /// Two streams are replayed and left with one correct row. One with no events keeps both until an operator removes one,
  /// and one whose replay fails partway keeps both until a later cycle replays it. Then the index is rebuilt and upserts
  /// find every row again.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <code-under-test>src/Whizbang.Core/Workers/DamagedIndexRepairStep.cs</code-under-test>
  [Test]
  [Timeout(300000)]
  public async Task ADamagedPerspectiveTable_IsRepairedFromItsEvents_AndAStreamWithoutEventsKeepsBothRowsAsync(CancellationToken cancellationToken) {
    var (first, second, lost, broken) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    // The broken stream has its events, and its replay fails on the way: once it does, neither of its rows may go.
    var fails = true;
    await using var sp = _services(() => Task.CompletedTask, onFirstRun: _ => Task.CompletedTask, failStream: id => fails && id == broken);
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = broken, Amount = 9m });
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = first, Amount = 100m });
    await _appendAsync(sp, new RebuildCreditedEvent { StreamId = second, Amount = 100m });
    await _appendAsync(sp, new RebuildDebitedEvent { StreamId = second, Amount = 75m });
    await _seedStaleLiveRowsAsync([first, second, lost, broken]);
    await _registerTableAsync();
    // As an upgrade adds it: the rows are older than the key column, whose default is never written into them.
    await _execAsync($"""
      ALTER TABLE {TABLE} DROP COLUMN deleted_id CASCADE;
      ALTER TABLE {TABLE} ADD COLUMN deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';
      ALTER TABLE {TABLE} ADD CONSTRAINT rebuild_balance_key PRIMARY KEY (id, deleted_id);
      """);
    await SqueezeScenarios.DamageAsync(ConnectionString, TABLE);
    await _seedStaleLiveRowsAsync([first, second, lost, broken]);
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE}")).IsEqualTo(8L)
      .Because("the damage is real: an upsert no longer finds the row and stores a second one");

    var logger = await _repairAsync(sp, cancellationToken);

    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE id = '{first}'")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<decimal>($"SELECT (data->>'Balance')::numeric FROM {TABLE} WHERE id = '{first}'")).IsEqualTo(100m);
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE id = '{second}'")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<decimal>($"SELECT (data->>'Balance')::numeric FROM {TABLE} WHERE id = '{second}'")).IsEqualTo(25m);
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE} WHERE id = '{lost}'")).IsEqualTo(2L)
      .Because("no event says which row is right, so neither is removed");
    await Assert.That(await _scalarAsync<string>($"SELECT string_agg(data->>'Balance', ',') FROM {TABLE} WHERE id = '{broken}'")).IsEqualTo("999,999")
      .Because("its replay failed partway, so both rows are as they were");
    await Assert.That(logger.Messages).Contains(m => m.Contains($"{broken}") && m.Contains("both rows are kept"));
    await Assert.That(logger.Messages).Contains(m => m.Contains($"{lost}") && m.Contains("both rows are kept"));

    await _execAsync($"DELETE FROM {TABLE} WHERE ctid = (SELECT min(ctid) FROM {TABLE} WHERE id = '{lost}')");
    fails = false;
    await _repairAsync(sp, cancellationToken);

    await Assert.That(await _scalarAsync<decimal>($"SELECT (data->>'Balance')::numeric FROM {TABLE} WHERE id = '{broken}'")).IsEqualTo(9m);
    await Assert.That(await SqueezeScenarios.BlankEntriesAsync(ConnectionString, "rebuild_balance_key", "deleted_id", TABLE)).IsEqualTo(0L);
    await _seedStaleLiveRowsAsync([first, second, lost, broken]);
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE}")).IsEqualTo(4L).Because("an upsert finds each row again");
  }

  private sealed class RepairLog : ILogger<DamagedIndexRepairStep> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }

  private static async Task<RepairLog> _repairAsync(ServiceProvider sp, CancellationToken cancellationToken) {
    var logger = new RepairLog();
    await using var scope = sp.CreateAsyncScope();
    await using var services = new ServiceCollection()
      .AddSingleton<IWorkCoordinator>(new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()))
      .AddSingleton(sp.GetRequiredService<IPerspectiveRebuilder>())
      .AddSingleton(sp.GetRequiredService<IPerspectiveTableSwapper>())
      .BuildServiceProvider();
    await new DamagedIndexRepairStep(Options.Create(new MaintenanceWorkerOptions()), logger).RunAsync(services, cancellationToken);
    return logger;
  }
}
