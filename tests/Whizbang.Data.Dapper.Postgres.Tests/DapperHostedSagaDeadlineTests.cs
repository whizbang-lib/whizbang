// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Sagas;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3412: a saga's abandon deadline on a started service of the Dapper driver. The saga's emitter arms it through the
/// saga deadline scheduler; the host's schedule worker fires it, the outbox drain sends it, the inbox receives it and
/// the framework's deadline router hands it to the saga service that armed it. The service refuses messages with no
/// security context: the deadline is armed with none, and arrives as the system for all tenants. Nothing here calls a
/// claim, a drain, a flush or a receptor.
/// </summary>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Sagas/Services/DispatcherSagaEventEmitter.cs</code-under-test>
[Category("Integration")]
[NotInParallel("ScopeContextAccessor")]
public class DapperHostedSagaDeadlineTests : PostgresTestBase {
  private const string SAGA = "HostedDeadlineSaga";
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task ADeadlineArmedByTheSagasEmitter_Fires_AndReachesTheSagaThatArmedIt_AsTheSystem_UnderAStrictPolicyAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = "preparing the database";
    var deliveries = new DeadlineDeliveries();
    try {
      // Another test fixture in this assembly declares a perspective whose DDL expects pgvector.
      await using (var setup = new NpgsqlConnection(ConnectionString)) {
        await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector;");
      }

      step = "starting the host";
      using var host = _buildHost(ConnectionString, deliveries);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var saga = (Guid)TrackedGuid.New();
      var entity = (Guid)TrackedGuid.New();
      var claimKey = SagaDeadlineGuard.ClaimKey(SAGA, saga);
      var deadline = new SagaAbandonDeadlineEvent {
        SagaName = SAGA,
        StreamId = saga,
        EntityId = entity,
        AbandonAfter = TimeSpan.FromDays(2),
        InitiatedAt = _alreadyDue - TimeSpan.FromDays(2),
      };

      step = "arming the deadline with no context, as background work arms one, and waiting for it at the saga";
      ScopeContextAccessor.CurrentContext = null;
      ScopeContextAccessor.CurrentInitiatingContext = null;
      bool armed, armedAgain;
      IReadOnlySet<string> held;
      await using (var scope = host.Services.CreateAsyncScope()) {
        var emitter = scope.ServiceProvider.GetRequiredService<ISagaEventEmitter>();
        armed = await emitter.ArmDeadlineAsync(claimKey, saga, SagaDeadlineGuard.ABANDON_DEADLINE, deadline, _alreadyDue, cancellationToken);
        armedAgain = await emitter.ArmDeadlineAsync(claimKey, saga, SagaDeadlineGuard.ABANDON_DEADLINE, deadline, _alreadyDue, cancellationToken);
        held = await emitter.FindClaimedAsync([claimKey], cancellationToken);
      }
      var delivered = await deliveries.First.Task.WaitAsync(cancellationToken);

      await Assert.That((armed, armedAgain)).IsEqualTo((true, false)).Because("the deadline is armed once, under the run's deadline claim");
      await Assert.That(held).Contains(claimKey);
      await Assert.That((delivered.Deadline.SagaName, delivered.Deadline.StreamId, delivered.Deadline.EntityId, delivered.Deadline.AbandonAfter))
        .IsEqualTo((SAGA, saga, entity, TimeSpan.FromDays(2))).Because("the saga receives the deadline it armed");
      await Assert.That((delivered.UserId, delivered.TenantId)).IsEqualTo(("SYSTEM", TenantConstants.AllTenants))
        .Because("armed with no context, it arrives as the system for all tenants, which a strict policy accepts");
      await using var read = new NpgsqlConnection(ConnectionString);
      await Assert.That(await read.ExecuteScalarAsync<string>("""
        SELECT count(*) || '|' || min(run_as) || '|' || bool_and(destination IS NOT NULL AND target IS NOT NULL)
               || '|' || bool_and(authority_principal_id IS NULL) || '|' || min(recurrence_kind)
        FROM wh_schedules WHERE schedule_key = @key
        """, new { key = $"saga:{saga:N}:{SagaDeadlineGuard.ABANDON_DEADLINE}" }))
        .IsEqualTo("1|1|true|true|0").Because("one keyed one-shot of the run, addressed, run as the system");
      await Assert.That(await read.ExecuteScalarAsync<long>(
          "SELECT count(*) FROM wh_outbox WHERE stream_id = @saga AND scheduled_for IS NOT NULL", new { saga }))
        .IsEqualTo(0L).Because("nothing was published on schedule: the deadline is the schedule's occurrence");
      await Assert.That(await read.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_dead_letters")).IsEqualTo(0L);
      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step}. Delivered so far: {deliveries.Count}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
    }
  }

  private static IHost _buildHost(string connectionString, DeadlineDeliveries deliveries) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // What a transport package registers: the deadline is sent, and received into this service's own inbox.
    builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .AddTransportConsumer();
    builder.Services.AddWhizbangPostgres(
      connectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    // A strict policy: a message with no security context is refused.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = false }));
    builder.Services.AddSingleton(deliveries);
    builder.Services.AddWhizbangSagas();
    builder.Services.AddSagaService<HostedDeadlineSaga>(SAGA, TimeSpan.FromDays(2));
    return builder.Build();
  }

  /// <summary>What the saga service was handed, and the context it was handed it in.</summary>
  internal sealed record DeadlineDelivery(SagaAbandonDeadlineEvent Deadline, string? UserId, string? TenantId);

  /// <summary>The deadlines the hosted saga service received.</summary>
  internal sealed class DeadlineDeliveries {
    private int _count;
    public TaskCompletionSource<DeadlineDelivery> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Count => Volatile.Read(ref _count);

    public void Add(DeadlineDelivery delivery) {
      Interlocked.Increment(ref _count);
      First.TrySetResult(delivery);
    }
  }

  /// <summary>A hand-written saga service as a host registers one; it records the deadline the router hands it.</summary>
  internal sealed class HostedDeadlineSaga(DeadlineDeliveries deliveries) : ISagaWatchdogParticipant, ISagaRunStreamOwner {
    // A participant with no runs of its own: there is no run stream to register.
    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) { }

    public string SagaName => SAGA;

    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) {
      var scope = ScopeContextAccessor.CurrentContext?.Scope;
      deliveries.Add(new DeadlineDelivery(deadline, scope?.UserId, scope?.TenantId));
      return Task.FromResult(true);
    }

    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      Task.FromResult(WatchdogTickOutcome.AlreadyComplete);

    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) =>
      throw new NotSupportedException("this test cancels nothing");
  }
}
