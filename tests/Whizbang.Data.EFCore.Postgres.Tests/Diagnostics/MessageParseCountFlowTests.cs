// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Lifecycle;
using Whizbang.Testing.MultiService;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Diagnostics;

/// <summary>
/// How many times one message is parsed on its way through a real service: a host started the way a consumer
/// starts one (the public <c>AddWhizbang</c> chain on Postgres), joined to a wire whose boundary is real JSON bytes,
/// with one event applied by two perspectives and a receptor at the last lifecycle stage. Each parse the framework
/// makes is reported through <see cref="MessageParseDiagnostics"/> with its site, so the counts here are the
/// measurement behind the runtime message cache's design and the pins each of its migrations must lower, never
/// raise.
/// </summary>
/// <remarks>
/// <para>
/// Each test waits on the exact transitions it measures (both perspectives applied to the stream, and the last
/// lifecycle stage fired for the event), then stops the host, which returns only once every worker has finished;
/// no parse of the measured message can happen after the counts are read.
/// </para>
/// <para>
/// The counts are what the code does today. A change that lowers one updates the pin in the same pull request and
/// says why; a change that raises one is a regression unless its pull request argues otherwise.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Observability/MessageParseDiagnostics.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class MessageParseCountFlowTests {
  private const string SHARED_TOPIC = "inbox";
  private PerTestDatabase _database;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _database = await PerTestDatabaseFactory.CreateAsync("parsecount");
  }

  [After(Test)]
  public async Task TeardownAsync() {
    Npgsql.NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(_database.Name);
  }

  /// <summary>A publish from this service: dispatcher, outbox, wire, and the event store feeding two perspectives.</summary>
  [Test]
  [Timeout(180000)]
  public async Task LocalPublish_OneEventTwoPerspectives_ParseCountsAsync(CancellationToken cancellationToken) {
    var wire = new RecordingWire(new InMemoryWireTransport(JsonContextRegistry.CreateCombinedOptions()));
    using var recorder = new MessageParseRecorder();
    var streamId = TrackedGuid.New().Value;
    Guid messageId;

    using (var host = _buildHost(wire)) {
      await _startAsync(host, cancellationToken);
      var done = _awaitFlow(host, streamId);

      var receipt = await host.Services.GetRequiredService<IDispatcher>().PublishAsync(_event(streamId));
      messageId = receipt.MessageId.Value;

      await done.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
      await host.StopAsync(cancellationToken);
    }

    _report("local publish", messageId, recorder, wire);
    var summary = recorder.Summarize(messageId);
    await Assert.That(summary.Select(s => s.Source).Distinct().ToList())
      .IsEquivalentTo([MessageParseSource.LifecycleStage, MessageParseSource.EventStoreRead])
      .Because("a local event is stored and drained; it never leaves on the wire in this topology");
    await Assert.That(_count(summary, MessageParseSource.LifecycleStage, MessageParseKind.Payload)).IsEqualTo(1)
      .Because("the five distribute stages of the flush share one parse of the payload (#1526, plans/message-cache.md step 1)");
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Payload)).IsEqualTo(2)
      .Because("the one drain session parses the event once per row, and there is one row per perspective (step 2)");
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Metadata)).IsEqualTo(2);
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Scope)).IsEqualTo(2);
    await Assert.That(recorder.CountFor(messageId)).IsEqualTo(7);
  }

  /// <summary>
  /// Issue #1759: a second drain session on a stream whose rows the first session applied, while the completions
  /// that delete those rows are still pending, skips the rows in the cooldown cache before parsing them. ClaimWorker
  /// re-sends every stream it still leases, by design, so this second session is the one #1712 measured.
  /// </summary>
  [Test]
  [Timeout(180000)]
  public async Task LocalPublish_ASecondDrainSession_ParsesNothingForRowsInCooldownAsync(CancellationToken cancellationToken) {
    var wire = new RecordingWire(new InMemoryWireTransport(JsonContextRegistry.CreateCombinedOptions()));
    using var recorder = new MessageParseRecorder();
    var streamId = TrackedGuid.New().Value;
    var drain = new CuedDrainChannel(new PerspectiveDrainChannel(), streamId);
    Guid messageId;

    using (var host = _buildHost(wire, drain, holdCompletions: true)) {
      await _startAsync(host, cancellationToken);
      var perspectives = host.Services.GetHostedWorkers().OfType<PerspectiveWorker>().Single();
      var done = _awaitFlow(host, streamId);
      var firstSession = drain.AwaitNextSessionAsync(perspectives, cue: false);

      var receipt = await host.Services.GetRequiredService<IDispatcher>().PublishAsync(_event(streamId));
      messageId = receipt.MessageId.Value;
      await Task.WhenAll(done, firstSession).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
      var parsedByTheFirstSession = recorder.CountFor(messageId);

      // The rows are still there (their completions are held) and every one is in the cooldown cache.
      await drain.AwaitNextSessionAsync(perspectives, cue: true).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
      await host.StopAsync(cancellationToken);

      await Assert.That(parsedByTheFirstSession).IsEqualTo(7);
    }

    _report("second drain session", messageId, recorder, wire);
    var summary = recorder.Summarize(messageId);
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Payload)).IsEqualTo(2)
      .Because("the second session finds both rows in the cooldown cache and parses neither (#1759)");
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Metadata)).IsEqualTo(2);
    await Assert.That(_count(summary, MessageParseSource.EventStoreRead, MessageParseKind.Scope)).IsEqualTo(2);
    await Assert.That(recorder.CountFor(messageId)).IsEqualTo(7);
  }

  /// <summary>
  /// #3260: a drain session that applies nothing, because its fetch failed as one can on a loaded database, leaves the
  /// rows to the next claim, which offers the stream again. The measurement waits for the session that applies them.
  /// </summary>
  [Test]
  [Timeout(180000)]
  public async Task LocalPublish_AFirstDrainSessionWhoseFetchFails_IsFollowedByTheOneThatIsMeasuredAsync(CancellationToken cancellationToken) {
    var wire = new RecordingWire(new InMemoryWireTransport(JsonContextRegistry.CreateCombinedOptions()));
    using var recorder = new MessageParseRecorder();
    var streamId = TrackedGuid.New().Value;
    var drain = new CuedDrainChannel(new PerspectiveDrainChannel(), streamId) { FailsTheFirstFetchOn = _database.ConnectionString };
    Guid messageId;

    using (var host = _buildHost(wire, drain, holdCompletions: true)) {
      await _startAsync(host, cancellationToken);
      var perspectives = host.Services.GetHostedWorkers().OfType<PerspectiveWorker>().Single();
      var done = _awaitFlow(host, streamId);
      var measuredSession = drain.AwaitNextSessionAsync(perspectives, cue: false);

      var receipt = await host.Services.GetRequiredService<IDispatcher>().PublishAsync(_event(streamId));
      messageId = receipt.MessageId.Value;
      await Task.WhenAll(done, measuredSession).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
      await host.StopAsync(cancellationToken);
    }

    await Assert.That(drain.FailedFetches).IsEqualTo(1);
    await Assert.That(recorder.CountFor(messageId)).IsEqualTo(7).Because("the session whose fetch failed read nothing to parse");
  }

  private static int _count(IReadOnlyList<MessageParseSiteCount> summary, MessageParseSource source, MessageParseKind kind) =>
    summary.Where(s => s.Source == source && s.Kind == kind).Sum(s => s.Count);

  private static ConsumerFanoutEvent _event(Guid streamId) => new() {
    StreamId = streamId,
    Title = "parse-count",
    ConditionLabels = ["a", "b", "c"]
  };

  private static void _report(string flow, Guid messageId, MessageParseRecorder recorder, RecordingWire wire) {
    var text = new StringBuilder();
    text.AppendLine(CultureInfo.InvariantCulture, $"PARSECOUNT flow={flow} message={messageId} total={recorder.CountFor(messageId)}");
    foreach (var line in recorder.Summarize(messageId)) {
      text.AppendLine(CultureInfo.InvariantCulture, $"PARSECOUNT   {line.Kind,-9} {line.Source,-18} {line.Site,-40} x{line.Count}");
    }
    foreach (var destination in wire.SubscribedDestinations) {
      text.AppendLine(CultureInfo.InvariantCulture, $"PARSECOUNT   subscribed {destination.Address}/{destination.RoutingKey}");
    }
    foreach (var (destination, type) in wire.Published) {
      text.AppendLine(CultureInfo.InvariantCulture, $"PARSECOUNT   published {destination.Address}/{destination.RoutingKey} {type}");
    }
    Console.WriteLine(text.ToString());
  }

  /// <summary>Completes when both perspectives have applied the stream and the last lifecycle stage has fired for it.</summary>
  private static Task _awaitFlow(IHost host, Guid streamId) {
    var perspectives = host.Services.GetHostedWorkers().OfType<PerspectiveWorker>().Single();
    var applied = new ConcurrentDictionary<string, byte>();
    var bothApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    perspectives.OnPerspectiveEventProcessed += e => {
      if (e.StreamId == streamId && applied.TryAdd(e.PerspectiveName, 0) && applied.Count == 2) {
        bothApplied.TrySetResult();
      }
    };
    // The awaiter's receptor lives in the testing package, so this assembly's receptor discovery does not register it.
    var lastStage = new LifecycleStageAwaiter<ConsumerFanoutEvent>(
      host, LifecycleStage.PostLifecycleInline, messageFilter: m => m.StreamId == streamId);
    return Task.WhenAll(bothApplied.Task, lastStage.WaitAsync(TimeSpan.FromSeconds(60)));
  }

  private IHost _buildHost(ITransport transport) =>
    // One drain session per stream. The claim re-emits every stream it still leases on every poll, by design, and
    // the worker runs several drain consumers, so how many sessions fetch the stream before its rows are flushed
    // depends on poll timing. Each one used to parse every row again. Pinning one session makes the count the cost
    // of a drain, which is what the pin measures.
    _buildHost(transport, new FirstEmissionPerStreamDrainChannel(new PerspectiveDrainChannel()), holdCompletions: false);

  private IHost _buildHost(ITransport transport, IPerspectiveDrainChannel drainChannel, bool holdCompletions) {
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = _database.ConnectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    builder.Services.AddSingleton(transport);
    // One shared topic in and out, as a service on a shared-topic topology runs: a publish leaves on the wire, and a
    // delivery from another service arrives on it.
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic(SHARED_TOPIC);
        r.Outbox.UseSharedTopic(SHARED_TOPIC);
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    builder.Services.Replace(ServiceDescriptor.Singleton(drainChannel));
    if (holdCompletions) {
      builder.Services.Replace(ServiceDescriptor.Singleton<IPerspectiveCompletionChannel>(
        sp => new HeldRowCompletionChannel(sp.GetRequiredService<PerspectiveCompletionFlushWorker>())));
    }
    return builder.Build();
  }

  private static async Task _startAsync(IHost host, CancellationToken cancellationToken) {
    await host.StartAsync(cancellationToken);
    await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
  }

  /// <summary>
  /// The drain channel, passing on only the first emission of each stream, so each stream is drained by exactly one
  /// session. Every later emission of the stream is a re-emission of rows the first session already fetched.
  /// </summary>
  private sealed class FirstEmissionPerStreamDrainChannel(IPerspectiveDrainChannel inner) : IPerspectiveDrainChannel {
    private readonly ConcurrentDictionary<Guid, byte> _emitted = new();

    public ChannelReader<Guid> Reader => inner.Reader;

    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      _emitted.TryAdd(streamId, 0) ? inner.WriteAsync(streamId, cancellationToken) : ValueTask.CompletedTask;

    public bool TryWrite(Guid streamId) => !_emitted.TryAdd(streamId, 0) || inner.TryWrite(streamId);

    public bool IsInFlight(Guid streamId) => inner.IsInFlight(streamId);

    public void MarkDraining(Guid streamId) => inner.MarkDraining(streamId);

    public void MarkDrained(Guid streamId) => inner.MarkDrained(streamId);
  }

  /// <summary>
  /// The drain channel for one measured stream: it passes on the stream's first emission and drops every other
  /// emission, so the stream is drained once, until the test cues a second session. The reader it hands the worker
  /// stamps the consumer loop that takes the stream with the current session number, so the test waits for exactly
  /// that session's batch and never for another batch the same loop runs.
  /// </summary>
  private sealed class CuedDrainChannel : IPerspectiveDrainChannel {
    private const string FETCH = "get_stream_events_with_origin_order";
    private static readonly AsyncLocal<int> _sessionTaken = new();
    private readonly PerspectiveDrainChannel _inner;
    private readonly Guid _streamId;
    private int _passed;
    private int _session;
    private bool _fetchRestored;

    public CuedDrainChannel(PerspectiveDrainChannel inner, Guid streamId) {
      _inner = inner;
      _streamId = streamId;
      Reader = new StampingReader(this);
    }

    public ChannelReader<Guid> Reader { get; }

    /// <summary>The database whose first fetch of the measured stream's rows fails; none by default.</summary>
    public string? FailsTheFirstFetchOn { get; init; }

    /// <summary>How many fetches were made to fail.</summary>
    public int FailedFetches { get; private set; }

    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      _passesFirst(streamId) ? _inner.WriteAsync(streamId, cancellationToken) : ValueTask.CompletedTask;

    public bool TryWrite(Guid streamId) => !_passesFirst(streamId) || _inner.TryWrite(streamId);

    public bool IsInFlight(Guid streamId) => _inner.IsInFlight(streamId);

    // The worker marks the stream right before its fetch and clears it whatever the session came to.
    public void MarkDraining(Guid streamId) {
      if (FailsTheFirstFetchOn is not null && FailedFetches == 0) {
        FailedFetches++;
        _renameTheFetch(FETCH, FETCH + "_away");
      }
      _inner.MarkDraining(streamId);
    }

    public void MarkDrained(Guid streamId) {
      if (FailsTheFirstFetchOn is not null && !_fetchRestored) {
        _fetchRestored = true;
        _renameTheFetch(FETCH + "_away", FETCH);
      }
      _inner.MarkDrained(streamId);
    }

    private void _renameTheFetch(string from, string to) {
      using var connection = new NpgsqlConnection(FailsTheFirstFetchOn);
      connection.Open();
      using var rename = connection.CreateCommand();
      rename.CommandText = $"ALTER FUNCTION public.{from} RENAME TO {to}";
      rename.ExecuteNonQuery();
    }

    private bool _passesFirst(Guid streamId) => streamId == _streamId && Interlocked.Exchange(ref _passed, 1) == 0;

    /// <summary>
    /// Completes when the batch of the next session on the measured stream ends: the first session, or, when
    /// <paramref name="cue"/> is set, a second one, started by writing the stream to the channel now.
    /// </summary>
    public Task AwaitNextSessionAsync(PerspectiveWorker worker, bool cue) {
      var session = Interlocked.Increment(ref _session);
      var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      void onBatchCycleComplete() {
        if (_sessionTaken.Value == session) {
          ended.TrySetResult();
        }
      }
      worker.OnBatchCycleComplete += onBatchCycleComplete;
      _ = ended.Task.ContinueWith(_ => worker.OnBatchCycleComplete -= onBatchCycleComplete, TaskScheduler.Default);
      if (cue) {
        _ = _inner.TryWrite(_streamId);
      }
      return ended.Task;
    }

    /// <summary>
    /// Reads the inner channel and stamps the consumer loop that takes the measured stream with the session number.
    /// The loop takes it in a synchronous call, so the stamp stays on the loop's execution context through the batch.
    /// </summary>
    private sealed class StampingReader(CuedDrainChannel owner) : ChannelReader<Guid> {
      public override bool TryRead(out Guid item) {
        if (!owner._inner.Reader.TryRead(out item)) {
          return false;
        }
        if (item == owner._streamId) {
          _sessionTaken.Value = Volatile.Read(ref owner._session);
        }
        return true;
      }

      public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
        owner._inner.Reader.WaitToReadAsync(cancellationToken);
    }
  }

  /// <summary>
  /// The perspective completion channel with every row completion held back, so the drained rows stay in the table
  /// for a second session to fetch, as they do in the window before a real flush deletes them. Cursors pass through.
  /// </summary>
  private sealed class HeldRowCompletionChannel(IPerspectiveCompletionChannel inner) : IPerspectiveCompletionChannel {
    // Held: the row stays leased and unprocessed, which is the state a second drain session finds it in.
    public ValueTask EnqueueEventWorkIdAsync(Guid eventWorkId, CancellationToken cancellationToken = default) =>
      ValueTask.CompletedTask;

    public ValueTask EnqueueCursorAsync(PerspectiveCursorCompletion cursor, CancellationToken cancellationToken = default) =>
      inner.EnqueueCursorAsync(cursor, cancellationToken);
  }

  /// <summary>The wire, with a record of what the host subscribed to and published.</summary>
  private sealed class RecordingWire(InMemoryWireTransport inner) : ITransport {
    private readonly ConcurrentQueue<TransportDestination> _subscribed = new();
    private readonly ConcurrentQueue<(TransportDestination, string?)> _published = new();

    public InMemoryWireTransport Inner { get; } = inner;
    public IReadOnlyList<TransportDestination> SubscribedDestinations => [.. _subscribed];
    public IReadOnlyList<(TransportDestination Destination, string? EnvelopeType)> Published => [.. _published];
    public bool IsInitialized => Inner.IsInitialized;
    public TransportCapabilities Capabilities => Inner.Capabilities;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Inner.InitializeAsync(cancellationToken);

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      _published.Enqueue((destination, envelopeType));
      return Inner.PublishAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken);
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      _subscribed.Enqueue(destination);
      return Inner.SubscribeBatchAsync(batchHandler, destination, batchOptions, cancellationToken);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      Inner.SendAsync<TRequest, TResponse>(requestEnvelope, destination, cancellationToken);
  }
}
