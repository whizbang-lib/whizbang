// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Sagas;
using Whizbang.Sagas.Services;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// A run's own events always land on its run stream (#2765), end to end on the Dapper driver, with nothing configured: a
/// stream type registered as a run stream (as the saga generator registers every saga's) is stored with AppendToArchived
/// AutoRestore from the host's own lifecycle options, so a completion published to its archived stream waits for the
/// stream's restore and is redriven into it. A write refused before the type was a run stream (a run stuck by an earlier
/// version) recovers the same way after the upgrade, through the restore step, with no operator step, and so does one on
/// the run stream of a hand-written saga registered with <c>AddSagaService</c> (#2772).
/// </summary>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
/// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
public class DapperArchivedRunStreamTests : PostgresTestBase {
  private const string ASSEMBLY = "Probe.DapperRuns";

  [Test]
  public async Task ACompletionPublishedToAnArchivedRunStream_IsStoredInItAfterTheRestoreAndRedrive_WithNothingConfiguredAsync() {
    var runType = _registerRun("Completed");
    var coordinator = _coordinator();
    await ((IWorkCoordinator)coordinator).SyncStreamTypePoliciesAsync(_hostLifecycle().AppendToArchivedPolicies());
    var stream = await _archivedRunAsync(coordinator, runType);

    var completion = (Guid)TrackedGuid.New();
    await coordinator.StoreOutboxMessagesAsync([_outbox(stream, completion, runType)], partitionCount: 10000);
    await Assert.That(await _deadLetterReasonAsync(completion)).IsEqualTo((int)MessageFailureReason.AwaitingRestore)
      .Because("a run stream restores for its own events: the completion waits for the restore instead of being refused");

    await _restoreAndRedriveAsync(completion);

    await Assert.That(await _storedEventsAsync(stream)).IsEqualTo(2L)
      .Because("the run's opening event is back and its completion is stored after it");
  }

  [Test]
  public async Task AWriteRefusedBeforeTheTypeWasARunStream_RecoversAfterTheUpgrade_ThroughTheRestoreStepAsync() {
    var runType = _registerRun("Upgraded");
    var coordinator = _coordinator();
    await ((IWorkCoordinator)coordinator).SyncStreamTypePoliciesAsync([]);
    var stream = await _archivedRunAsync(coordinator, runType);
    var completion = (Guid)TrackedGuid.New();
    await coordinator.StoreOutboxMessagesAsync([_outbox(stream, completion, runType)], partitionCount: 10000);
    await Assert.That(await _deadLetterReasonAsync(completion)).IsEqualTo((int)MessageFailureReason.StreamArchived)
      .Because("the control: before the upgrade the type refused, and the completion was held for review");

    await ((IWorkCoordinator)coordinator).SyncStreamTypePoliciesAsync(_hostLifecycle().AppendToArchivedPolicies());
    await _restoreAndRedriveAsync(completion);

    await Assert.That(await _storedEventsAsync(stream)).IsEqualTo(2L)
      .Because("the step moved the held completion onto the restore, restored the stream, and recovery stored it");
  }

  [Test]
  public async Task AHandWrittenSagaRegisteredWithAddSagaService_RecoversItsRefusedWriteAfterTheUpgrade_WithNothingConfiguredAsync() {
    var runType = TypeNameFormatter.FormatClrTypeName(typeof(HandWrittenRunInitiated));
    var coordinator = _coordinator();
    await ((IWorkCoordinator)coordinator).SyncStreamTypePoliciesAsync([]);
    var stream = await _archivedRunAsync(coordinator, runType);
    var completion = (Guid)TrackedGuid.New();
    await coordinator.StoreOutboxMessagesAsync([_outbox(stream, completion, runType)], partitionCount: 10000);
    await Assert.That(await _deadLetterReasonAsync(completion)).IsEqualTo((int)MessageFailureReason.StreamArchived)
      .Because("the control: before the upgrade a hand-written saga's run stream refused, and the completion was held for review");

    // The upgraded host: the saga is registered as it always was, and the host's own lifecycle options are synced at start.
    var services = new ServiceCollection();
    services.AddSagaService<HandWrittenRunSaga>(HandWrittenRunSaga.NAME, TimeSpan.FromHours(1));
    services.AddWhizbangWorkers();
    await using (var host = services.BuildServiceProvider()) {
      await ((IWorkCoordinator)coordinator).SyncStreamTypePoliciesAsync(
        host.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value.AppendToArchivedPolicies());
    }
    await _restoreAndRedriveAsync(completion);

    await Assert.That(await _storedEventsAsync(stream)).IsEqualTo(2L)
      .Because("AddSagaService made the run stream AutoRestore, so the step moved the held completion onto the restore (#2772)");
  }

  [Test]
  public async Task ARunWhoseFirstStoredEventIsAnItemEvent_IsNotPurgedByTheItemsPolicy_AndIsLoggedAsync() {
    var runType = _registerRun("TypedAsItem");
    const string itemType = ASSEMBLY + ".TypedAsItemSaga+ItemStartedEvent";
    var coordinator = _coordinator();
    var run = (Guid)TrackedGuid.New();
    var item = (Guid)TrackedGuid.New();
    await coordinator.StoreOutboxMessagesAsync([_outbox(run, (Guid)TrackedGuid.New(), itemType)], partitionCount: 10000);
    await coordinator.StoreOutboxMessagesAsync([_outbox(run, (Guid)TrackedGuid.New(), runType)], partitionCount: 10000);
    await coordinator.StoreOutboxMessagesAsync([_outbox(item, (Guid)TrackedGuid.New(), itemType)], partitionCount: 10000);
    var log = new CapturedLog();
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), false, (string?)null, null);
    services.AddLogging(b => b.AddProvider(log));
    services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2090, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    services.Configure<StreamLifecycleOptions>(o => {
      o.Enabled = true;
      o.Types[itemType] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(30), Action = StreamLifecycleAction.Purge };
    });
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<Whizbang.Core.Lifecycle.StreamDispositionStep>().Single();

    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(await _storedEventsAsync(item)).IsEqualTo(0L).Because("the control: the item policy does purge an item's stream");
    await Assert.That(await _storedEventsAsync(run)).IsEqualTo(2L).Because("a stream that holds a run's event is a run (#3359)");
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await Assert.That(await conn.ExecuteScalarAsync<string>("SELECT stream_type FROM wh_stream_lifecycle WHERE stream_id = @run", new { run })).IsEqualTo(runType);
    await Assert.That(log.Warnings.Any(w => w.Contains(run.ToString(), StringComparison.Ordinal))).IsTrue()
      .Because("the driver gives the ledger the host's logger, so a correction is seen");
  }

  // ===== Helpers =====

  private sealed class CapturedLog : ILoggerProvider, ILogger {
    public System.Collections.Concurrent.ConcurrentQueue<string> Warnings { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (IsEnabled(logLevel)) {
        Warnings.Enqueue(formatter(state, exception));
      }
    }
  }


  // A run stream type, as SagaRunStreams registers a saga's; unique per test, so no test sees another's.
  private static string _registerRun(string name) {
    var runType = $"{ASSEMBLY}.{name}{(Guid)TrackedGuid.New():N}Saga+InitiatedEvent";
    RunStreamDeclarations.Register(new RunStreamDeclaration(runType, $"saga-closed:{name}:"));
    return runType;
  }

  // The lifecycle options a host that configures nothing builds.
  private static StreamLifecycleOptions _hostLifecycle() {
    var services = new ServiceCollection();
    services.AddWhizbangWorkers();
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;
  }

  // A run stream holding its opening event, archived whole.
  private async Task<Guid> _archivedRunAsync(DapperWorkCoordinator coordinator, string runType) {
    var stream = (Guid)TrackedGuid.New();
    await coordinator.StoreOutboxMessagesAsync([_outbox(stream, (Guid)TrackedGuid.New(), runType)], partitionCount: 10000);
    await Assert.That((await _archiveStore().WriteAsync(ArchiveBatch.WholeStream(stream))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    return stream;
  }

  // One maintenance cycle of the restore step as the driver registers it, then the recovery service redrives the write.
  private async Task _restoreAndRedriveAsync(Guid write) {
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), false, (string?)null, null);
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    await using (var maintenance = provider.CreateAsyncScope()) {
      var step = maintenance.ServiceProvider.GetServices<IMaintenanceStep>().OfType<ArchiveRestoreRequestStep>().Single();
      await step.RunAsync(maintenance.ServiceProvider, CancellationToken.None);
    }
    await using var scope = provider.CreateAsyncScope();
    var recovery = scope.ServiceProvider.GetRequiredService<IDeadLetterRecoveryService>();
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.SourceId == write);
    await Assert.That(due.FailureReason).IsEqualTo(MessageFailureReason.AwaitingRestore);
    await Assert.That(await recovery.RecoverAsync(due.DeadLetterId)).IsTrue();
  }

  private async Task<int?> _deadLetterReasonAsync(Guid write) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await conn.ExecuteScalarAsync<int?>("SELECT failure_reason FROM wh_dead_letters WHERE source_id = @write", new { write });
  }

  private async Task<long> _storedEventsAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE stream_id = @stream", new { stream });
  }

  private PostgresTableArchiveStore _archiveStore() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  private DapperWorkCoordinator _coordinator() =>
    new(ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(), NullLogger<DapperWorkCoordinator>.Instance);

  /// <summary>The initiated event of <see cref="HandWrittenRunSaga"/>: the first event of every run's stream.</summary>
  internal sealed class HandWrittenRunInitiated : ISagaInitiatedEvent {
    public string SagaName { get; set; } = HandWrittenRunSaga.NAME;
    public Guid EntityId { get; set; }
    public IReadOnlyList<string> ItemIdentifiers { get; set; } = [];
    public int TotalItems { get; set; }
    public IReadOnlyList<string>? HookNames { get; set; }
  }

  /// <summary>A hand-written saga service as a host registers one; only its registration is exercised.</summary>
  internal sealed class HandWrittenRunSaga : ISagaWatchdogParticipant, ISagaRunStreamOwner {
    public const string NAME = "DapperHandWrittenRun";
    public string SagaName => NAME;
    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) => SagaRunStreams.Register<HandWrittenRunInitiated>(sagaName);
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      throw new NotSupportedException("only the registration is exercised");
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) =>
      throw new NotSupportedException("only the registration is exercised");
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) =>
      throw new NotSupportedException("only the registration is exercised");
  }

  private static OutboxMessage _outbox(Guid streamId, Guid messageId, string runType) => new() {
    MessageId = messageId,
    Destination = "run-topic",
    Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"k\":1}"), []),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[" + runType + ", " + ASSEMBLY + "]], Whizbang.Core",
    MessageType = runType + ", " + ASSEMBLY,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    StreamId = streamId,
    IsEvent = true,
  };
}
