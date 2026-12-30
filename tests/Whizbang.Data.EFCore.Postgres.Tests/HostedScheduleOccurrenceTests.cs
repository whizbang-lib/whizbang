// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Attributes;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>#3282: an event type that had another name when schedules of it were set.</summary>
[PinnedId("6c0b5d1e-93a7-4f28-b1c4-2e7f8d9a0b36")]
public sealed record RenamedReminderDue([property: StreamId] Guid ReminderId) : IEvent {
  /// <summary>The stored name it had before the rename.</summary>
  public const string FormerName = "Whizbang.Data.EFCore.Postgres.Tests.ReminderElapsed, Whizbang.Data.EFCore.Postgres.Tests";
}

/// <summary>Receives an occurrence of <see cref="RenamedReminderDue"/> where a service receives its own schedules'.</summary>
[FireAt(LifecycleStage.PreOutboxInline)]
public sealed class RenamedReminderDueReceptor : IReceptor<RenamedReminderDue> {
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> _received = [];

  /// <summary>Completes when <paramref name="reminder"/> is received.</summary>
  public static Task ReceivedAsync(Guid reminder) => _of(reminder).Task;

  /// <inheritdoc />
  public ValueTask HandleAsync(RenamedReminderDue message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    _of(message.ReminderId).TrySetResult();
    return ValueTask.CompletedTask;
  }

  private static TaskCompletionSource _of(Guid reminder) =>
    _received.GetOrAdd(reminder, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>
/// #3018: an occurrence the temporal engine fires reaches its built-in receptor through a service started the way a
/// consumer starts it. The host's own schedule worker claims the due schedule, the occurrence goes through the outbox,
/// and the outbox drain hands it to the receptor the driver registered: a scheduled prefix truncate calls the stream
/// truncator with the occurrence's values, and a scheduled integrity check runs the check it names. Nothing here calls
/// the claim or a receptor. Each schedule's first fire is already past on the database's clock, so it is due the moment
/// it is stored, and the test waits on the truncator and the runner being called, never on time.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxLifecycleReach.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ScheduledPrefixTruncateReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedScheduleOccurrenceTests {
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task AScheduledPrefixTruncate_AndAScheduledIntegrityCheck_AreDeliveredByTheHostedPipelineAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedocc", cancellationToken: cancellationToken);
    var truncator = new RecordingTruncator();
    var runner = new RecordingSweepRunner();
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, truncator, runner);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var authority = (Guid)TrackedGuid.New();
      var stream = (Guid)TrackedGuid.New();

      step.Name = "scheduling a prefix truncate and waiting for the truncator to be called";
      await schedules.CreateAsync(PrefixTruncateSchedule.Recurring(
        "hosted-truncate-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: true),
        TimeSpan.FromDays(3650), authority) with { StartAt = _alreadyDue }, cancellationToken);
      var truncated = await truncator.Called.Task.WaitAsync(cancellationToken);

      step.Name = "scheduling an integrity check and waiting for the runner to be called";
      await schedules.CreateAsync(new ScheduleDefinition {
        Key = "hosted-check-" + stream.ToString("N"),
        StreamId = (Guid)TrackedGuid.New(),
        Kind = RecurrenceKind.OneShot,
        StartAt = _alreadyDue,
        // #3282: as the framework registers its checks; an ephemeral occurrence is delivered like any other.
        Ephemeral = true,
        EventType = TypeNameFormatter.Format(typeof(ScheduledIntegritySweep)),
        EventDataJson = JsonSerializer.Serialize(new ScheduledIntegritySweep { Check = IntegrityCheck.SealRecheck },
          JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledIntegritySweep))),
        AuthorityPrincipalId = authority,
      }, cancellationToken);
      var check = await runner.Called.Task.WaitAsync(cancellationToken);

      await Assert.That(truncated).IsEqualTo((stream, 7L, Disposition.Archive))
        .Because("the occurrence's stream, cut and disposition reach the truncator as scheduled");
      await Assert.That(check).IsEqualTo(IntegrityCheck.SealRecheck).Because("the scheduled check is the one that runs");
      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      Npgsql.NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// #3282: a one-shot is set months ahead and its event type is renamed meanwhile. The type's pinned-type ledger records
  /// the former name, as the rename rules require, and the occurrence must still reach the receptor. A second one-shot on
  /// the same stream, due later under the current name, is the signal: the drain hands a stream's occurrences over in the
  /// order they fired, so once it is received the renamed one was received too, or never will be.
  /// </summary>
  [Test]
  [Timeout(300_000)]
  public async Task AOneShotSetBeforeItsTypeWasRenamed_ReachesTheReceptorOfTheRenamedTypeAsync(CancellationToken testToken) {
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedren", cancellationToken: cancellationToken);
    try {
      // What the JSON context generator emits for a former name the ledger records.
      JsonContextRegistry.RegisterTypeName(
        RenamedReminderDue.FormerName, typeof(RenamedReminderDue), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      using var host = _buildHost(database.ConnectionString, new RecordingTruncator(), new RecordingSweepRunner(),
        services => services.Replace(ServiceDescriptor.Singleton<IMessageTypeCatalog>(new CatalogAfterTheRename())));
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var (stream, renamed, current) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

      foreach (var (reminder, eventType, at) in ((Guid, string, DateTimeOffset)[])[
          (renamed, RenamedReminderDue.FormerName, _alreadyDue),
          (current, TypeNameFormatter.Format(typeof(RenamedReminderDue)), _alreadyDue.AddDays(1))]) {
        await schedules.CreateAsync(new ScheduleDefinition {
          StreamId = stream,
          Kind = RecurrenceKind.OneShot,
          StartAt = at,
          EventType = eventType,
          EventDataJson = JsonSerializer.Serialize(new RenamedReminderDue(reminder),
            JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RenamedReminderDue))),
          AuthorityPrincipalId = (Guid)TrackedGuid.New(),
        }, cancellationToken);
      }
      await RenamedReminderDueReceptor.ReceivedAsync(current).WaitAsync(cancellationToken);

      await Assert.That(RenamedReminderDueReceptor.ReceivedAsync(renamed).IsCompleted).IsTrue()
        .Because("the occurrence set under the type's former name is delivered to the type it is now");
      await host.StopAsync(cancellationToken);
    } finally {
      Npgsql.NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>The service's catalog, with the former name the ledger records for the renamed type.</summary>
  private sealed class CatalogAfterTheRename : IMessageTypeCatalog {
    private static readonly IReadOnlyList<MessageTypeCatalogEntry> _entries = [
      .. new Generated.GeneratedMessageTypeCatalog().GetAll().Select(static e => e.Type == typeof(RenamedReminderDue)
        ? e with { FormerNames = [TypeNameFormatter.GetFullName(RenamedReminderDue.FormerName)] }
        : e),
      .. new Whizbang.Core.Generated.GeneratedMessageTypeCatalog().GetAll()];

    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _entries;
  }

  private static IHost _buildHost(
      string connectionString, IStreamPrefixTruncator truncator, IIntegritySweepRunner runner, Action<IServiceCollection>? configure = null) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = connectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // Without a publish strategy a host's outbox drain is disabled; this is what a transport package registers.
    builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    // What the built-in receptors call, recorded: the truncate and the checks themselves are tested where they live.
    builder.Services.Replace(ServiceDescriptor.Singleton(truncator));
    builder.Services.Replace(ServiceDescriptor.Singleton(runner));
    configure?.Invoke(builder.Services);
    return builder.Build();
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Records the first truncate it is asked for.</summary>
  private sealed class RecordingTruncator : IStreamPrefixTruncator {
    public TaskCompletionSource<(Guid Stream, long Through, Disposition Disposition)> Called { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      Called.TrySetResult((streamId, throughVersion, disposition));
      return Task.FromResult(new StreamTruncateResult("truncated", 0));
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }

  /// <summary>Records the first check it is asked to run.</summary>
  private sealed class RecordingSweepRunner : IIntegritySweepRunner {
    public TaskCompletionSource<IntegrityCheck> Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task RunSweepOnceAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RunCheckOnceAsync(IntegrityCheck check, CancellationToken cancellationToken) {
      // The host's own integrity work may run a check of its own; the scheduled one is the seal recheck.
      if (check == IntegrityCheck.SealRecheck) {
        Called.TrySetResult(check);
      }
      return Task.CompletedTask;
    }
  }
}
