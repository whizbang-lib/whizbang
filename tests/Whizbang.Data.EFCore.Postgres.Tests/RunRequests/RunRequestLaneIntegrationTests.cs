// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Perspectives;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Testing;

namespace Whizbang.Data.EFCore.Postgres.Tests.RunRequests;

/// <summary>
/// #3344 against a live server, through the Postgres driver's own registration: a <c>deep-audit</c> request recorded in
/// <c>wh_run_requests</c> is claimed, runs its audit on the maintenance lane's heavy slot at the lane's default size, and
/// is recorded Done, on the tick the request wakes the worker for and on the interval's own tick. It used to wait for the
/// heavy slot its own tick held until the lane's bound failed it.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.RunRequests.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/MaintenanceLane.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public sealed class RunRequestLaneIntegrationTests : EFCoreTestBase {
  private const string DEEP_AUDIT = "deep-audit";
  private static readonly Guid _request = Guid.Parse("03440000-0000-0000-0000-0000000000f1");

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ADeepAuditRequest_RunsToItsEnd_OnTheRealLaneAtItsDefaultSizeAsync(bool onTheRequestTick, CancellationToken cancellationToken) {
    var audit = new AuditLog();
    await using var provider = _host(audit);
    var lane = (WatchedMaintenanceLane)provider.GetRequiredService<IMaintenanceLane>();
    var worker = provider.GetRequiredService<MaintenanceWorker>();
    await Assert.That(MaintainerDuty.IsThisInstancesTurn(provider)).IsTrue();
    await Assert.That(RunIntegrityNowCommand.Checks).Contains(DEEP_AUDIT);
    await Assert.That(((MaintenanceLane)provider.GetRequiredService<DbContextMaintenanceLanes>().Registered).Size)
      .IsEqualTo(new ConnectionLaneOptions().MaintenanceSize);

    if (onTheRequestTick) {
      using var completed = new SemaphoreSlim(0);
      worker.RequestTickCompleted += () => completed.Release();
      await worker.StartAsync(cancellationToken);
      // The start's own tick runs first; an empty request tick after it says the loop is waiting out the interval.
      worker.RequestImmediateTick();
      await completed.WaitAsync(cancellationToken);
      await _submitAsync(provider, cancellationToken);
      worker.RequestImmediateTick();
      await completed.WaitAsync(cancellationToken);
      await worker.StopAsync(cancellationToken);
    } else {
      await _submitAsync(provider, cancellationToken);
      await MaintenanceTestDriver.RunOnceAsync(worker, cancellationToken);
    }

    var row = await _rowAsync(provider, cancellationToken);
    await Assert.That(lane.Waits).IsEmpty().Because("the request holds no slot, so the audit's heavy slot is free");
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done).Because($"the request ended with: {row.Error}");
    await Assert.That(row.Results.Single().Name).IsEqualTo(DEEP_AUDIT);
    await Assert.That(row.Results.Single().Outcome).IsEqualTo(RunTaskOutcome.Ran);
    await Assert.That(lane.Borrows.Count(b => b == "Heavy IntegrityAuditWorker.Audit")).IsEqualTo(1);
    await Assert.That(audit.Messages.Exists(m => m.Contains("completed a full coverage pass over the store", StringComparison.Ordinal))).IsTrue()
      .Because($"the audit walked the store on its slot; it logged: {string.Join(" | ", audit.Messages)}");
  }

  private static async Task _submitAsync(ServiceProvider provider, CancellationToken cancellationToken) {
    await using var scope = provider.CreateAsyncScope();
    var submitted = await scope.ServiceProvider.GetRequiredService<IRunRequestStore>().SubmitAsync(
      new RunRequestSubmission { RequestId = _request, Kind = RunRequestKinds.INTEGRITY, Targets = [DEEP_AUDIT] },
      provider.GetRequiredService<TimeProvider>().GetUtcNow(), cancellationToken);
    await Assert.That(submitted.Recorded).IsTrue();
  }

  private static async Task<RunRequest> _rowAsync(ServiceProvider provider, CancellationToken cancellationToken) {
    await using var scope = provider.CreateAsyncScope();
    return (await scope.ServiceProvider.GetRequiredService<IRunRequestStore>().GetAsync(_request, cancellationToken))!;
  }

  private ServiceProvider _host(AuditLog audit) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = new NpgsqlConnectionStringBuilder(ConnectionString).ConnectionString,
      ["Whizbang:Housekeeping:SettledCooldown"] = "00:00:00",
      ["Whizbang:Workers:Maintenance:FirstPassJitter"] = "0",
    }).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "lane-svc", "lane-host", Environment.ProcessId));
    services.AddSingleton<IDispatcher>(new RebuildEventDispatcherDouble());
    services.AddSingleton<ILogger<IntegrityAuditWorker>>(audit);
    services.AddWhizbangWorkers();
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    // One instance and no role assignment loop, so it has the maintainer's turn.
    services.RemoveAll<DutyHolderWorker>();
    // The driver's own lane, watched, so a borrow that would wait fails the test at once instead of after ten minutes.
    services.AddSingleton<IMaintenanceLane>(sp =>
      new WatchedMaintenanceLane(sp.GetRequiredService<DbContextMaintenanceLanes>().Registered, opens: true));
    return services.BuildServiceProvider();
  }

  private sealed class AuditLog : ILogger<IntegrityAuditWorker> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }
}
