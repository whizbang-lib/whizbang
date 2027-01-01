// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A message dead-lettered because the build that received it had no serializer registration for its type is handled
/// after the fixed build starts, with no operator action (#3220), and a malformed payload dead-lettered beside it stays
/// held for review.
/// </summary>
/// <remarks>
/// <para>
/// Before #3220 both were dead-lettered as SerializationError, held on arrival with no recovery attempts, and the
/// generation replay a new build runs re-offers pending rows only, so the fixed build left the registration gap's pile
/// waiting for an operator.
/// </para>
/// <para>
/// Real PostgreSQL for the inbox, the dead-letter store and the recovery; the real <see cref="InboxDispatchWorker"/> and
/// <see cref="DeadLetterRecoveryWorker"/> on each build, told apart by their generation. The registration gap is a type name
/// of this run's own that the first build has not registered and the second has, so the first build's refusal is the real
/// deserializer's and nothing another test registers can close it.
/// </para>
/// </remarks>
/// <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/DeadLetterRecoveryWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1540_AMissingRegistrationIsReplayedOnceAfterADeploy.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class MissingRegistrationReplayIntegrationTests : EFCoreTestBase {

  /// <summary>The message the first build cannot read under the gap's name.</summary>
  public record RegistrationGapProbeEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>Its consumer, inline before the inbox commit so the commit signal orders it.</summary>
  [FireAt(LifecycleStage.PreInboxInline)]
  public sealed class RegistrationGapProbeReceptor : IReceptor<RegistrationGapProbeEvent> {
    public static ConcurrentDictionary<Guid, bool> Handled { get; } = new();
    public ValueTask HandleAsync(RegistrationGapProbeEvent message, CancellationToken cancellationToken = default) {
      Handled[message.Id] = true;
      return ValueTask.CompletedTask;
    }
  }

  [Test]
  public async Task AMessageDeadLetteredForAMissingRegistration_IsHandledAfterTheFixedBuildStarts_WithNoOperatorActionAsync() {
    var firstBuild = $"gap-build-1/{(Guid)TrackedGuid.New():N}";
    var fixedBuild = $"gap-build-2/{(Guid)TrackedGuid.New():N}";
    // A name no build has registered yet: the gap.
    var gapName = $"{typeof(RegistrationGapProbeEvent).FullName}, RegistrationGapProbe.{(Guid)TrackedGuid.New():N}";
    var gap = new RegistrationGapProbeEvent((Guid)TrackedGuid.New());
    var malformedId = (Guid)TrackedGuid.New();

    var (provider, jsonOptions) = await _createServicesAsync();
    await using (provider) {
      // The first build receives both and dead-letters both.
      var gapWork = await _receiveAsync(JsonSerializer.SerializeToElement(gap, jsonOptions), gapName, gap.Id, jsonOptions);
      var malformedWork = await _receiveAsync(
        JsonElement.Parse("""{"Id":"not-a-guid"}"""), TypeNameFormatter.Format(typeof(RegistrationGapProbeEvent)), malformedId,
        jsonOptions);
      await _dispatchUntilDeadLetteredAsync(provider, firstBuild, gapWork);
      await _dispatchUntilDeadLetteredAsync(provider, firstBuild, malformedWork);
      var (gapReason, _) = await _deadLetterOfAsync(gap.Id);
      var (malformedReason, _) = await _deadLetterOfAsync(malformedId);
      await Assert.That(gapReason).IsEqualTo((int)MessageFailureReason.SerializerRegistrationMissing)
        .Because("a type the build has not registered is the build's gap");
      await Assert.That(malformedReason).IsEqualTo((int)MessageFailureReason.SerializationError)
        .Because("JSON the serializer refuses is the payload's own fault");

      // The first build's recovery holds both: a retry on it fails the same way.
      var onFirstBuild = await _startRecoveryAndScanOnceAsync(provider, firstBuild);
      await Assert.That(onFirstBuild.TotalHeld).IsEqualTo(2L);
      await Assert.That(onFirstBuild.TotalRecovered).IsEqualTo(0L);

      // The fixed build registers the type under the name the gap was sent with, and starts. Nobody touches the rows.
      JsonContextRegistry.RegisterTypeName(gapName, typeof(RegistrationGapProbeEvent), jsonOptions.TypeInfoResolver!);
      var onFixedBuild = await _startRecoveryAndScanOnceAsync(provider, fixedBuild);

      await Assert.That(onFixedBuild.TotalGenerationReplays).IsEqualTo(1L)
        .Because("the fixed build's start replays the registration gap's held dead letter, and only it");
      await Assert.That(onFixedBuild.TotalRecovered).IsEqualTo(1L);
      await Assert.That((await _deadLetterOfAsync(malformedId)).Status).IsEqualTo((int)DeadLetterRecoveryStatus.HoldForReview)
        .Because("a malformed payload stays held for review: no build reads it");

      var recovered = await _readInboxRowAsync(gap.Id, jsonOptions);
      await Assert.That(recovered.MessageType).IsEqualTo(gapName);
      var commit = await _dispatchUntilCommittedAsync(provider, fixedBuild, recovered);
      await Assert.That(RegistrationGapProbeReceptor.Handled.ContainsKey(gap.Id)).IsTrue()
        .Because("the replayed message reaches its receptor on the fixed build");
      await Assert.That((commit.InboxCompletion.Status & (int)MessageProcessingStatus.EventStored) != 0).IsTrue();
    }
  }

  /// <summary>A message as the first build has it, and as the build that is deployed last does.</summary>
  public record LaterProbeEvent([property: StreamId] Guid Id, int Total) : IEvent;

  /// <summary>Its later version: what was a number is an amount.</summary>
  public record LaterProbeEventNow([property: StreamId] Guid Id, LaterProbeAmount Total) : IEvent;

  /// <summary>An amount.</summary>
  public record LaterProbeAmount(int Units, string Currency);

  /// <summary>The later version's consumer.</summary>
  [FireAt(LifecycleStage.PreInboxInline)]
  public sealed class LaterProbeReceptor : IReceptor<LaterProbeEventNow> {
    public static ConcurrentDictionary<Guid, LaterProbeAmount> Handled { get; } = new();
    public ValueTask HandleAsync(LaterProbeEventNow message, CancellationToken cancellationToken = default) {
      Handled[message.Id] = message.Total;
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>
  /// #3375: a service that falls a version behind catches up by itself. The sender was deployed first, and its message waits
  /// through a deploy that does not bring the version, which a replay given once to the next build would have spent.
  /// </summary>
  [Test]
  public async Task AMessageOfALaterVersion_IsHandledByTheFirstBuildThatHasIt_WithNoOperatorActionAsync() {
    var (first, next, upgraded) = ($"later-1/{(Guid)TrackedGuid.New():N}", $"later-2/{(Guid)TrackedGuid.New():N}", $"later-3/{(Guid)TrackedGuid.New():N}");
    var key = $"Shop.LaterProbe{(Guid)TrackedGuid.New():N}";
    var name = $"{key}, Shop.Contracts";
    var sent = new LaterProbeEventNow((Guid)TrackedGuid.New(), new LaterProbeAmount(5, "USD"));

    var (provider, jsonOptions) = await _createServicesAsync();
    await using (provider) {
      JsonContextRegistry.RegisterTypeName(name, typeof(LaterProbeEvent), jsonOptions.TypeInfoResolver!);
      var work = await _receiveAsync(JsonSerializer.SerializeToElement(sent, jsonOptions), name, sent.Id, jsonOptions, new MessageContractStamp { Version = 2 });
      await _dispatchUntilDeadLetteredAsync(provider, first, work);
      await Assert.That((await _deadLetterOfAsync(sent.Id)).Reason).IsEqualTo((int)MessageFailureReason.WrittenByALaterVersion);
      await Assert.That((await _startRecoveryAndScanOnceAsync(provider, first)).TotalRecovered).IsEqualTo(0L);

      // A deploy without the version: the message is there after it as before.
      var between = await _startRecoveryAndScanOnceAsync(provider, next);
      await Assert.That((between.TotalGenerationReplays, between.TotalRecovered)).IsEqualTo((0L, 0L));
      await Assert.That((await _deadLetterOfAsync(sent.Id)).Status).IsEqualTo((int)DeadLetterRecoveryStatus.HoldForReview);

      // The deploy that brings it. Nobody touches the row.
      JsonContextRegistry.RegisterTypeName(name, typeof(LaterProbeEventNow), jsonOptions.TypeInfoResolver!);
      MessageContracts.Registered.Register(typeof(LaterProbeEventNow), 2, key);
      await Assert.That((await _startRecoveryAndScanOnceAsync(provider, upgraded)).TotalRecovered).IsEqualTo(1L);
      var released = await _readInboxRowAsync(sent.Id, jsonOptions);
      await Assert.That(released.Envelope.Contract).IsEqualTo(new MessageContractStamp { Version = 2 }).Because("it still says what it was written as");
      _ = await _dispatchUntilCommittedAsync(provider, upgraded, released);
      await Assert.That(LaterProbeReceptor.Handled.GetValueOrDefault(sent.Id)).IsEqualTo(sent.Total);
    }
  }

  // ===== Helpers =====

  /// <summary>Stores a delivery in the inbox, as a transport does, and returns the work the inbox drain would hand dispatch.</summary>
  private async Task<InboxWork> _receiveAsync(JsonElement payload, string messageType, Guid id, JsonSerializerOptions jsonOptions,
      MessageContractStamp? contract = null) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = payload,
      Contract = contract,
      Hops = [new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = (Guid)TrackedGuid.New(), ServiceName = "upstream-service", HostName = "upstream-host", ProcessId = 1,
        },
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-a", UserId = "SYSTEM" }),
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, jsonOptions);
    await coordinator.StoreInboxMessagesAsync([new InboxMessage {
      MessageId = id,
      HandlerName = "RegistrationGapProbeHandler",
      Envelope = envelope,
      EnvelopeType = TypeNameFormatter.AssemblyQualifiedName(typeof(MessageEnvelope<JsonElement>)),
      MessageType = messageType,
      StreamId = id,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    }], partitionCount: 100);
    return _work(id, envelope, messageType);
  }

  private static InboxWork _work(Guid id, IMessageEnvelope<JsonElement> envelope, string messageType) => new() {
    MessageId = id,
    Envelope = envelope,
    MessageType = messageType,
    StreamId = id,
    PartitionNumber = 0,
    Attempts = 1,
    Status = MessageProcessingStatus.Stored,
    Flags = WorkBatchOptions.None,
  };

  private async Task<(int Reason, int Status)> _deadLetterOfAsync(Guid messageId) {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT failure_reason, recovery_status FROM wh_dead_letters WHERE source_id = @id ORDER BY dead_lettered_at LIMIT 1";
    q.Parameters.AddWithValue("id", messageId);
    await using var r = await q.ExecuteReaderAsync();
    await Assert.That(await r.ReadAsync()).IsTrue().Because("the message was dead-lettered");
    return (r.GetInt32(0), r.GetInt32(1));
  }

  /// <summary>Reads the inbox row recovery re-entered back, as the inbox drain hands it to dispatch.</summary>
  private async Task<InboxWork> _readInboxRowAsync(Guid messageId, JsonSerializerOptions jsonOptions) {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var read = conn.CreateCommand();
    read.CommandText = "SELECT message_type, event_data::text FROM wh_inbox WHERE message_id = @id";
    read.Parameters.AddWithValue("id", messageId);
    await using var reader = await read.ExecuteReaderAsync();
    await Assert.That(await reader.ReadAsync()).IsTrue().Because("recovery re-enters the dead letter through the inbox");
    var envelope = (IMessageEnvelope<JsonElement>)JsonSerializer.Deserialize(
      reader.GetString(1), jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    return _work(messageId, envelope, reader.GetString(0));
  }

  /// <summary>Starts a build's recovery worker, waits for its first scan (after the startup sweeps), and stops it.</summary>
  private static async Task<DeadLetterRecoveryWorker> _startRecoveryAndScanOnceAsync(ServiceProvider provider, string generation) {
    var worker = new DeadLetterRecoveryWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(new DeadLetterRecoveryOptions {
        ScanIntervalMinutes = 60,
        ScanBatchSize = 50,
        GenerationReplayStaggerMinutes = 0,
        AutoCanaryOnNewGeneration = false,
      }),
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      generationProvider: new FixedGeneration(generation),
      logger: NullLogger<DeadLetterRecoveryWorker>.Instance,
      notificationListener: new Whizbang.Core.Notifications.NoOpWorkNotificationListener());
    var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnScanCompleted += () => scanned.TrySetResult();
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await scanned.Task.WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
    return worker;
  }

  /// <summary>Runs one work item through a build's inbox dispatch worker until it leaves dispatch dead-lettered.</summary>
  private async Task _dispatchUntilDeadLetteredAsync(ServiceProvider provider, string generation, InboxWork work) {
    await using var ctx = CreateDbContext();
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    await _runAsync(provider, generation, work, inbox, handlerCommit, new EFCoreDeadLetterStore<WorkCoordinationDbContext>(ctx),
      inbox.Released(work.MessageId));
    await Assert.That(handlerCommit.First.Task.IsCompleted).IsFalse()
      .Because("a row whose payload could not be read is never completed");
  }

  /// <summary>Runs one work item through a build's inbox dispatch worker until its commit is enqueued.</summary>
  private static async Task<HandlerCommitRequest> _dispatchUntilCommittedAsync(ServiceProvider provider, string generation, InboxWork work) {
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    await _runAsync(provider, generation, work, inbox, handlerCommit, NullDeadLetterStore.Instance, handlerCommit.First.Task);
    return await handlerCommit.First.Task;
  }

  private static async Task _runAsync(
      ServiceProvider provider, string generation, InboxWork work, FakeInboxChannelWriter inbox,
      FakeHandlerCommitChannel handlerCommit, IDeadLetterStore deadLetters, Task done) {
    var runtimeRegistry = provider.GetRequiredService<IReceptorRegistry>();
    ScopeContextAccessor.CurrentInitiatingContext = null;
    ScopeContextAccessor.CurrentContext = null;
    var worker = new InboxDispatchWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: provider.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: new FakeFailureChannel(),
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: provider.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 30, MaxRenewalsPerWork = 6 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 60 }),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(
        new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"),
        Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: runtimeRegistry,
      deadLetterStore: deadLetters,
      generationProvider: new FixedGeneration(generation),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      leaseRegistry: new LeaseRegistry());

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await inbox.WriteAsync(work, cts.Token);
      await done.WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
      ScopeContextAccessor.CurrentInitiatingContext = null;
      ScopeContextAccessor.CurrentContext = null;
    }
  }

  private async Task<(ServiceProvider Provider, JsonSerializerOptions JsonOptions)> _createServicesAsync() {
    await base.SetupAsync();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped(_ => CreateDbContext());

    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    services.AddSingleton(jsonOptions);
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    services.AddScoped<IWorkCoordinator>(sp =>
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IDeadLetterRecoveryService>(sp =>
      new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddSingleton<IDeadLetterRecoveryPolicy>(
      new DefaultDeadLetterRecoveryPolicy(Options.Create(new DeadLetterRecoveryOptions())));

    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services.AddWhizbangLifecycleMessageDeserializer();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();

    return (services.BuildServiceProvider(), jsonOptions);
  }

  private sealed class FixedGeneration(string generation) : IGenerationProvider {
    public string GetGeneration() => generation;
  }

  private sealed class FakeInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _released = new();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    /// <summary>Completes when the worker releases the message's in-flight entry, which a dead-letter move ends with.</summary>
    public Task Released(Guid messageId) =>
      _released.GetOrAdd(messageId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) =>
      _released.GetOrAdd(messageId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeHandlerCommitChannel : IInboxHandlerCommitChannel {
    public TaskCompletionSource<HandlerCommitRequest> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      First.TrySetResult(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class FakeFailureChannel : IFailureChannel {
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) =>
      ValueTask.CompletedTask;
  }
}
