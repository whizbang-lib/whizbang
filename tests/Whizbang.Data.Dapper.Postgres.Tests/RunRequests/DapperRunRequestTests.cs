// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.RunRequests;

namespace Whizbang.Data.Dapper.Postgres.Tests.RunRequests;

/// <summary>
/// #3290 on the Dapper driver's database: a run-now command reaches the receptor, the request is recorded on the
/// receiving instance, the duty holder's tick claims and runs it, and each task's outcome is on the row. The driver's
/// registration is turn-key: the store, the receptor's registrar and the durable-signal retention action.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/RunRequests/RunRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/RunRequests/PostgresRunRequestStore.cs</code-under-test>
[Category("Integration")]
public sealed class DapperRunRequestTests : PostgresTestBase {
  private static readonly DateTimeOffset _now = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
  private static readonly Guid _instance = Guid.Parse("06000000-0000-0000-0000-0000000000a1");

  private ServiceProvider _services(List<string> ran) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddLogging();
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(_now));
    services.AddSingleton<IServiceInstanceProvider>(new Instance());
    services.AddSingleton(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, Schema: null));
    services.AddWhizbangPostgresRunRequests();
    services.AddRunNowAction(RunRequestKinds.WORKER, "journey-step", _ => {
      ran.Add("journey-step");
      return Task.FromResult(RunNowActionResult.Ran("journeyed"));
    });
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task ACommand_IsRecordedByTheReceptor_ClaimedOnTheHoldersTick_AndEndsWithItsOutcomeAsync() {
    var ran = new List<string>();
    await using var provider = _services(ran);
    var receptor = new RunRequestReceptor(provider.GetRequiredService<RunRequestIntake>());
    var requestId = Guid.Parse("06000000-0000-0000-0000-000000000001");
    var command = new RunWorkerNowCommand(["journey-step"]) { RequestId = requestId, Reason = "journey", RequestedBy = "operator-a" };

    await receptor.HandleAsync(command);
    await receptor.HandleAsync(command);
    await using (var scope = provider.CreateAsyncScope()) {
      await provider.GetRequiredService<RunRequestExecutor>().RunPendingAsync(scope.ServiceProvider, CancellationToken.None);
    }

    await Assert.That(ran).IsEquivalentTo(["journey-step"]).Because("a redelivered command is one request, run once");
    await using var read = provider.CreateAsyncScope();
    var row = (await read.ServiceProvider.GetRequiredService<IRunRequestStore>().GetAsync(requestId, CancellationToken.None))!;
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(row.ClaimedBy).IsEqualTo(_instance);
    await Assert.That(row.Results.Single()).IsEqualTo(new RunTaskResult("journey-step", RunTaskOutcome.Ran, 0, "journeyed"));
  }

  [Test]
  public async Task TheReceptor_RecordsEachCommandKind_AndRefusesAnUnknownNameByNameAsync() {
    await using var provider = _services([]);
    var receptor = new RunRequestReceptor(provider.GetRequiredService<RunRequestIntake>());
    var maintenance = Guid.Parse("06000000-0000-0000-0000-000000000011");
    var integrity = Guid.Parse("06000000-0000-0000-0000-000000000012");

    await receptor.HandleAsync(new RunMaintenanceNowCommand(["no-such-task"]) { RequestId = maintenance });
    await receptor.HandleAsync(new RunIntegrityNowCommand(RunNowActionNames.CHECKPOINT) { RequestId = integrity });

    await using var scope = provider.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IRunRequestStore>();
    var refused = (await store.GetAsync(maintenance, CancellationToken.None))!;
    await Assert.That(refused.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(refused.Error!).Contains("no-such-task");
    var check = (await store.GetAsync(integrity, CancellationToken.None))!;
    await Assert.That(check.Status).IsEqualTo(RunRequestStatus.Pending).Because("the check is recorded for the duty holder");
    await Assert.That(check.Kind).IsEqualTo(RunRequestKinds.INTEGRITY);
    await Assert.That(check.Targets).IsEquivalentTo([RunNowActionNames.CHECKPOINT]);
    await Assert.That(() => new RunRequestReceptor(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheDriversRegistration_IsTurnKey_AndIdempotentAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangPostgresRunRequests();
    services.AddWhizbangPostgresRunRequests();

    await Assert.That(services.Count(d => d.ServiceType == typeof(IRunRequestStore))).IsEqualTo(1);
    await Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService))).IsEqualTo(1);
    await Assert.That(services.Single(d => d.ServiceType == typeof(IRunRequestStore)).Lifetime).IsEqualTo(ServiceLifetime.Scoped)
      .Because("a store used in a maintenance-lane scope opens its connections on the lane");
    await Assert.That(() => new PostgresRunRequestStore(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheRegistrar_RegistersTheReceptorForEachCommandAtTheThreeDefaultStages_AndNothingWithoutARegistryAsync() {
    var registry = new CapturingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();
    await using var bare = new ServiceCollection().BuildServiceProvider();
    var nullServices = new ServiceCollection();
    nullServices.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    nullServices.AddWhizbangRunRequests();
    await using var nullDefault = nullServices.BuildServiceProvider();
    var noIntake = new ServiceCollection();
    noIntake.AddSingleton<IReceptorRegistry>(new CapturingRegistry());
    await using var withoutIntake = noIntake.BuildServiceProvider();

    var registrar = new RunRequestReceptorRegistrar(provider);
    await registrar.StartAsync(CancellationToken.None);
    await registrar.StopAsync(CancellationToken.None);
    await new RunRequestReceptorRegistrar(bare).StartAsync(CancellationToken.None);
    await new RunRequestReceptorRegistrar(nullDefault).StartAsync(CancellationToken.None);
    await new RunRequestReceptorRegistrar(withoutIntake).StartAsync(CancellationToken.None);

    await Assert.That(registry.Registered).IsEquivalentTo([
      (typeof(RunMaintenanceNowCommand), LifecycleStage.LocalImmediateInline), (typeof(RunIntegrityNowCommand), LifecycleStage.LocalImmediateInline),
      (typeof(RunWorkerNowCommand), LifecycleStage.LocalImmediateInline), (typeof(RunMaintenanceNowCommand), LifecycleStage.PreOutboxInline),
      (typeof(RunIntegrityNowCommand), LifecycleStage.PreOutboxInline), (typeof(RunWorkerNowCommand), LifecycleStage.PreOutboxInline),
      (typeof(RunMaintenanceNowCommand), LifecycleStage.PostInboxInline), (typeof(RunIntegrityNowCommand), LifecycleStage.PostInboxInline),
      (typeof(RunWorkerNowCommand), LifecycleStage.PostInboxInline),
    ]);
  }

  [Test]
  public async Task DurableSignalRetention_IsANameWhereTheNotificationsAreRegisteredAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddLogging();
    services.AddSingleton(new PgDurableSignalRetentionWorker(
      Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }),
      new ConfigurationBuilder().Build(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<PgDurableSignalRetentionWorker>.Instance));
    services.AddWhizbangPostgresNotifications();
    await using var provider = services.BuildServiceProvider();
    var action = provider.GetServices<IRunNowAction>().Single(a => a.Name == RunNowActionNames.DURABLE_SIGNAL_RETENTION);

    var result = await action.RunAsync(new RunNowActionContext(provider,
      new RunRequest { RequestId = Guid.Empty, Kind = RunRequestKinds.WORKER, TargetRole = "maintainer" }, _now, CancellationToken.None));

    await Assert.That(result.Outcome).IsEqualTo(RunTaskOutcome.Ran);
    await Assert.That(result.Detail).IsEqualTo("0 signals removed");
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId => _instance;
    public string ServiceName => "dapper-run-requests";
    public string HostName => "host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { ServiceName = ServiceName, InstanceId = InstanceId, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class CapturingRegistry : IReceptorRegistry {
    public List<(Type Message, LifecycleStage Stage)> Registered { get; } = [];
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      Registered.Add((typeof(TMessage), stage));
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }
}
