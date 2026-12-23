// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2092 and #2098 end to end on a real store: a queued backfill of a type with more events than the owner's answer
/// bound receives every event, across several windows, each requested only after the previous one answered, and ends
/// complete. The requester's paced worker, the owner's redelivery receptor and the requester's answer receptor are the
/// production ones; only the transport between them is the test, which carries each message by hand.
/// </summary>
/// <remarks>
/// The worker's loop runs on <see cref="TickedClock"/>, whose timer fires when the test says so (#3260). The loop re-arms its
/// timer at the end of every tick, and advancing a plain fake clock while it does fires nothing: the timer is then due one
/// period after the new time, which no step of the test supplies, and the test waited for a window nobody would ask for.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/SubscriptionBackfillWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BackfillWindowAnswerReceptor.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RedeliveryBuildGate")]   // the owner receptor's per-process build gate is shared state
[Category("Shard4")]
public class PacedBackfillEndToEndTests : EFCoreTestBase {
  private const string TYPE = "Contracts.PacedThing";
  private static readonly DateTimeOffset _start = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(120_000)]
  public async Task ATypeLargerThanTheOwnerBound_ArrivesWhole_AcrossSeveralWindows_AndTheBackfillCompletesAsync(CancellationToken testToken) {
    await using var seedContext = CreateDbContext();
    var conn = (NpgsqlConnection)seedContext.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) {
      await conn.OpenAsync(testToken);
    }
    var seeded = new List<Guid>();
    for (var i = 1; i <= 7; i++) {
      seeded.Add(await _seedAsync(conn, TrackedGuid.New().Value, i));
    }
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var serializer = new EnvelopeSerializer(jsonOptions);
    var clock = new TickedClock(_start);
    var integrity = Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    // The requesting service: its paced worker and its answer receptor, over the shared store.
    var requests = new ChannelTransport();
    var requester = new ServiceCollection();
    requester.AddScoped<IWorkCoordinator>(_ => _coordinator());
    requester.AddSingleton<ITransport>(requests);
    requester.AddSingleton<IEnvelopeSerializer>(serializer);
    requester.AddSingleton<IServiceInstanceProvider>(new NamedInstance("billing-svc"));
    requester.AddSingleton<TimeProvider>(clock);
    requester.AddSingleton(integrity);
    var consumer = new TransportConsumerOptions();
    consumer.Destinations.Add(new TransportDestination("inbox"));
    requester.AddSingleton(consumer);
    await using var requesterServices = requester.BuildServiceProvider();
    using var requesterScope = requesterServices.CreateScope();
    var coordinator = requesterScope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    await coordinator.EnqueueSubscriptionBackfillsAsync([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, TYPE)], testToken);
    var answerReceptor = new BackfillWindowAnswerReceptor(
      requesterServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackfillWindowAnswerReceptor>.Instance);

    // The owning service: its redelivery receptor, whose answer bound (3) is smaller than the type (7 events).
    var answers = new ChannelTransport();
    var owner = new ServiceCollection();
    owner.AddScoped<IWorkCoordinator>(_ => _coordinator());
    owner.AddSingleton<ITransport>(answers);
    owner.AddSingleton<IEnvelopeSerializer>(serializer);
    owner.AddSingleton<IServiceInstanceProvider>(new NamedInstance("orders-svc"));
    owner.AddSingleton(new RedeliveryPumpOptions { MaxEventsPerRequest = 3, SelectPageSize = 2 });
    owner.AddSingleton(integrity);
    await using var ownerServices = owner.BuildServiceProvider();
    var ownerReceptor = new RedeliveryRequestReceptor(
      ownerServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    using var worker = new SubscriptionBackfillWorker(
      requesterServices.GetRequiredService<IServiceScopeFactory>(), integrity, NullLogger<SubscriptionBackfillWorker>.Instance, clock);
    await worker.StartAsync(testToken);
    var delivered = new List<Guid>();
    var windows = 0;
    try {
      BackfillWindowAnswer answer;
      do {
        // A minute of the worker's clock buys a window; the worker asks only once the last one has answered.
        await clock.TickAsync(testToken);
        var request = _payload<RequestRedeliveryCommand>(requests.TakePublished(), jsonOptions);
        windows++;
        await clock.TickAsync(testToken);
        await Assert.That(requests.Published.Reader.Count).IsEqualTo(0).Because("a window awaiting its answer is not followed by another");
        await ownerReceptor.HandleAsync(request, testToken);
        answer = _drainOwner(answers, jsonOptions, delivered);
        await answerReceptor.HandleAsync(answer, testToken);
      } while (answer.HasMore && windows < 10);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(windows).IsEqualTo(3).Because("3 + 3 + 1: every window stops at the owner's bound of 3 and says so (#2098)");
    await Assert.That(delivered).IsEquivalentTo(seeded).Because("every event of the type arrives, each exactly once");
    var progress = (await coordinator.GetSubscriptionBackfillsAsync(testToken)).Single();
    await Assert.That(progress.Outcome).IsEqualTo(SubscriptionBackfillOutcome.Complete);
    await Assert.That(progress.EventsReceived).IsEqualTo(7L);
    await Assert.That(progress.WindowsRequested).IsEqualTo(3L);
  }

  /// <summary>
  /// An owner can answer before the requester's publish call returns: a fast owner on an in-process or low-latency
  /// transport, or a requester whose continuation is delayed on a loaded host. The answer must still be applied. If the
  /// requester recorded the window as requested only after the publish returned, the answer would find no window
  /// awaiting it and be dropped as late, and the backfill would stall until the answer timeout re-asked the window.
  /// The transport here runs the owner and the answer receptor inside the publish call, so the answer always lands
  /// before the publish returns.
  /// </summary>
  [Test]
  [Timeout(120_000)]
  public async Task AnAnswerThatLandsBeforeThePublishReturns_IsApplied_AndTheBackfillCompletesAsync(CancellationToken testToken) {
    await using var seedContext = CreateDbContext();
    var conn = (NpgsqlConnection)seedContext.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) {
      await conn.OpenAsync(testToken);
    }
    var seeded = new List<Guid>();
    for (var i = 1; i <= 7; i++) {
      seeded.Add(await _seedAsync(conn, TrackedGuid.New().Value, i));
    }
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var serializer = new EnvelopeSerializer(jsonOptions);
    var clock = new TickedClock(_start);
    var integrity = Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    var answers = new ChannelTransport();
    var owner = new ServiceCollection();
    owner.AddScoped<IWorkCoordinator>(_ => _coordinator());
    owner.AddSingleton<ITransport>(answers);
    owner.AddSingleton<IEnvelopeSerializer>(serializer);
    owner.AddSingleton<IServiceInstanceProvider>(new NamedInstance("orders-svc"));
    owner.AddSingleton(new RedeliveryPumpOptions { MaxEventsPerRequest = 3, SelectPageSize = 2 });
    owner.AddSingleton(integrity);
    await using var ownerServices = owner.BuildServiceProvider();
    var ownerReceptor = new RedeliveryRequestReceptor(
      ownerServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

    // Each window's outcome, recorded from inside the publish once its answer was handled: the answer, and the backfill's
    // progress as the answer left it.
    var outcomes = new List<(BackfillWindowAnswer Answer, SubscriptionBackfillCursor Progress)>();
    var delivered = new List<Guid>();
    BackfillWindowAnswerReceptor? answerReceptor = null;
    IWorkCoordinator? reader = null;
    var requests = new AnsweringTransport(async (published, cancellationToken) => {
      var request = _payload<RequestRedeliveryCommand>(published, jsonOptions);
      await ownerReceptor.HandleAsync(request, cancellationToken);
      var answer = _drainOwner(answers, jsonOptions, delivered);
      await answerReceptor!.HandleAsync(answer, cancellationToken);
      var progress = (await reader!.GetSubscriptionBackfillsAsync(cancellationToken)).Single();
      outcomes.Add((answer, progress));
    });
    var requester = new ServiceCollection();
    requester.AddScoped<IWorkCoordinator>(_ => _coordinator());
    requester.AddSingleton<ITransport>(requests);
    requester.AddSingleton<IEnvelopeSerializer>(serializer);
    requester.AddSingleton<IServiceInstanceProvider>(new NamedInstance("billing-svc"));
    requester.AddSingleton<TimeProvider>(clock);
    requester.AddSingleton(integrity);
    var consumer = new TransportConsumerOptions();
    consumer.Destinations.Add(new TransportDestination("inbox"));
    requester.AddSingleton(consumer);
    await using var requesterServices = requester.BuildServiceProvider();
    using var requesterScope = requesterServices.CreateScope();
    reader = requesterScope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    await reader.EnqueueSubscriptionBackfillsAsync([new SubscriptionBackfillSeed(Guid.Empty, string.Empty, TYPE)], testToken);
    answerReceptor = new BackfillWindowAnswerReceptor(
      requesterServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackfillWindowAnswerReceptor>.Instance);

    using var worker = new SubscriptionBackfillWorker(
      requesterServices.GetRequiredService<IServiceScopeFactory>(), integrity, NullLogger<SubscriptionBackfillWorker>.Instance, clock);
    await worker.StartAsync(testToken);
    try {
      var ticks = 0;
      do {
        await clock.TickAsync(testToken);
        ticks++;
        await Assert.That(outcomes).Count().IsEqualTo(ticks).Because("each tick asks for one window and has its answer before it ends");
      } while (outcomes[^1].Answer.HasMore && outcomes[^1].Progress.Window == outcomes[^1].Answer.Window
               && outcomes[^1].Progress.AnswerDueBy is null && outcomes.Count < 10);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }

    foreach (var (answer, progress) in outcomes) {
      await Assert.That((progress.Window, progress.AnswerDueBy)).IsEqualTo((answer.Window, (DateTimeOffset?)null))
        .Because($"window {answer.Window} was recorded as requested before it left, so its answer, landing inside the publish, applied to it");
    }
    await Assert.That(outcomes).Count().IsEqualTo(3);
    await Assert.That(delivered).IsEquivalentTo(seeded);
    var final = (await reader.GetSubscriptionBackfillsAsync(testToken)).Single();
    await Assert.That(final.Outcome).IsEqualTo(SubscriptionBackfillOutcome.Complete);
    await Assert.That(final.EventsReceived).IsEqualTo(7L);
    await Assert.That(final.WindowsRequested).IsEqualTo(3L);
  }

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() =>
    new(CreateDbContext(), JsonContextRegistry.CreateCombinedOptions());

  /// <summary>
  /// Takes the owner's bundles for one window, recording their events, up to and including its answer. The owner's
  /// receptor has returned, so everything it answered with is there.
  /// </summary>
  private static BackfillWindowAnswer _drainOwner(ChannelTransport answers, JsonSerializerOptions jsonOptions, List<Guid> delivered) {
    while (true) {
      var (envelope, envelopeType) = answers.TakePublished();
      if (envelopeType!.Contains(nameof(BackfillWindowAnswer), StringComparison.Ordinal)) {
        return _payload<BackfillWindowAnswer>((envelope, envelopeType), jsonOptions);
      }
      delivered.AddRange(_payload<RedeliveryComposite>((envelope, envelopeType), jsonOptions).InnerEventIds);
    }
  }

  private static T _payload<T>((IMessageEnvelope Envelope, string? EnvelopeType) published, JsonSerializerOptions jsonOptions) =>
    (T)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)published.Envelope).Payload.GetRawText(), jsonOptions.GetTypeInfo(typeof(T)))!;

  private static async Task<Guid> _seedAsync(NpgsqlConnection conn, Guid streamId, int version) {
    var eventId = TrackedGuid.New().Value;
    await using (var store = conn.CreateCommand()) {
      store.CommandText = @"
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags)
        VALUES (@event, @stream, @stream, 'TestAggregate', @type, NULL, @version, nextval('wh_commit_seq'), 0)";
      store.Parameters.AddWithValue("event", eventId);
      store.Parameters.AddWithValue("stream", streamId);
      store.Parameters.AddWithValue("type", TYPE);
      store.Parameters.AddWithValue(nameof(version), version);
      await store.ExecuteNonQueryAsync();
    }
    await using var body = conn.CreateCommand();
    body.CommandText = "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@event, '{\"seeded\":true}'::jsonb, '{}'::jsonb)";
    body.Parameters.AddWithValue("event", eventId);
    await body.ExecuteNonQueryAsync();
    return eventId;
  }

  /// <summary>
  /// The worker's clock, with its loop's timer in the test's hands: each <see cref="TickAsync"/> fires it once, whatever
  /// it is armed for, and returns when the tick has ended, which the loop reports by re-arming the timer. So no advance can
  /// miss the timer, and no tick runs that the test did not ask for.
  /// </summary>
  private sealed class TickedClock(DateTimeOffset start) : FakeTimeProvider(start) {
    private readonly Channel<TimeSpan> _ended = Channel.CreateUnbounded<TimeSpan>();
    private Action? _fire;

    /// <summary>One tick of the loop, a minute after the last one: enough to buy a window.</summary>
    public async Task TickAsync(CancellationToken cancellationToken) {
      Advance(TimeSpan.FromMinutes(1));
      _fire!();
      await _ended.Reader.ReadAsync(cancellationToken);
    }

    // The first timer is the loop's, made with the worker.
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      if (_fire is not null) {
        return base.CreateTimer(callback, state, dueTime, period);
      }
      _fire = () => callback(state);
      return new LoopTimer(_ended.Writer);
    }

    private sealed class LoopTimer(ChannelWriter<TimeSpan> ended) : ITimer {
      public bool Change(TimeSpan dueTime, TimeSpan period) => ended.TryWrite(period);

      public void Dispose() {
        // Fired by hand: nothing is armed.
      }

      public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
  }

  private sealed class ChannelTransport : ITransport {
    public Channel<(IMessageEnvelope Envelope, string? EnvelopeType)> Published { get; } =
      Channel.CreateUnbounded<(IMessageEnvelope, string?)>();

    /// <summary>The next message, which the step before it has already published.</summary>
    public (IMessageEnvelope Envelope, string? EnvelopeType) TakePublished() =>
      Published.Reader.TryRead(out var published) ? published : throw new InvalidOperationException("Nothing was published.");

    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) =>
      Published.Writer.WriteAsync((envelope, envelopeType), cancellationToken).AsTask();
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  /// <summary>A transport that hands each published message to <paramref name="onPublish"/> and returns only once it is done.</summary>
  private sealed class AnsweringTransport(
      Func<(IMessageEnvelope Envelope, string? EnvelopeType), CancellationToken, Task> onPublish) : ITransport {
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) =>
      onPublish((envelope, envelopeType), cancellationToken);
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  private sealed class NamedInstance(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }
}
