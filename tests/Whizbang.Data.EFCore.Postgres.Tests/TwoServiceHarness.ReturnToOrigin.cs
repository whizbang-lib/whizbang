// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3246: the reverse path. The harness's wire runs from the origin to the consumer; this sends events the consumer holds
/// back to the origin, as a consumer on a release before #2032 answered a repair: one redelivery bundle that names the
/// consumer as every event's origin and carries each event as the consumer stores it (its id, its stored body, its stream,
/// and the consumer's own commit sequence as the answerer's position). The origin receives it as a deployed service does:
/// its real <see cref="InboxDispatchWorker"/> expands and commits the bundle through its own coordinator, and the claim's
/// emit chain then copies whatever children were committed into its event store.
/// </summary>
internal sealed partial class TwoServiceHarness {
  /// <summary>The domains the origin's routing owns, which its checkpoints announce.</summary>
  public IReadOnlyList<string> OriginOwnedDomains => _engine.OriginOwnedDomains ?? [];

  /// <summary>
  /// Sends the events the consumer holds under <paramref name="heldIds"/> back to the origin in one redelivery bundle that
  /// names the consumer as their origin, through the origin's inbox dispatch worker. Returns the ids the origin's event store
  /// gained.
  /// </summary>
  public async Task<List<Guid>> SendBackToTheOriginAsync(IReadOnlyList<Guid> heldIds) {
    var held = await _heldOnTheConsumerAsync(heldIds);
    if (held.Count != heldIds.Count) {
      throw new InvalidOperationException($"the consumer holds {held.Count} of the {heldIds.Count} events to send back");
    }
    var bundle = new RedeliveryComposite {
      StreamId = held[0].Stream,
      OriginServiceId = ConsumerId,
      InnerEventIds = [.. held.Select(e => e.Id)],
      InnerTypeNames = [.. held.Select(e => e.Type)],
      InnerPayloads = [.. held.Select(e => e.Payload)],
      InnerStreamIds = [.. held.Select(e => e.Stream)],
      InnerCommitSequences = [.. held.Select(e => (long?)e.CommitSequence)],
    };
    var bundleId = TrackedGuid.New().Value;
    var work = new InboxWork {
      MessageId = bundleId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(bundleId),
        Payload = JsonElement.Parse("{}"),
        Hops = [new MessageHop {
          Type = HopType.Current,
          Timestamp = _clock,
          ServiceInstance = new ServiceInstanceInfo { ServiceName = CONSUMER_NAME, InstanceId = ConsumerId, HostName = "consumer", ProcessId = 1 },
        }],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        SourceServiceId = ConsumerId,
      },
      MessageType = TypeNameFormatter.Format(typeof(RedeliveryComposite)),
      StreamId = held[0].Stream,
      PartitionNumber = 0,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };

    await _dispatchOnTheOriginAsync(work, bundle);
    return await _emitOnTheOriginAsync(bundle.InnerEventIds);
  }

  private sealed record HeldRow(Guid Id, Guid Stream, string Type, JsonElement Payload, long CommitSequence);

  private async Task<List<HeldRow>> _heldOnTheConsumerAsync(IReadOnlyList<Guid> ids) {
    await using var conn = await _openAsync(Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT es.event_id, es.stream_id, es.event_type::text, COALESCE(eb.event_data::text, '{}'), es.commit_sequence
      FROM wh_event_store es LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.event_id = ANY(@ids)
      ORDER BY array_position(@ids, es.event_id)
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var rows = new List<HeldRow>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      using var payload = JsonDocument.Parse(reader.GetString(3));
      rows.Add(new HeldRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), payload.RootElement.Clone(), reader.GetInt64(4)));
    }
    return rows;
  }

  // The origin's real dispatch worker over the bundle; returns once the bundle's row is released, the worker's last act
  // after its commit, and fails when the worker recorded a failure instead.
  private async Task _dispatchOnTheOriginAsync(InboxWork work, RedeliveryComposite bundle) {
    var provider = _originProvider!;
    var inbox = new ReleasingInboxChannel();
    var failures = new RecordingFailures();
    var worker = new InboxDispatchWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: provider.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: new UnusedCommitChannel(),
      failureChannel: failures,
      options: Microsoft.Extensions.Options.Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Microsoft.Extensions.Options.Options.Create(new WorkCoordinatorOptions()),
      logger: _loggers.CreateLogger<InboxDispatchWorker>(),
      integrityOptions: Microsoft.Extensions.Options.Options.Create(Options),
      lifecycleMessageDeserializer: new BundleDeserializer(bundle),
      leaseHandleOptions: Microsoft.Extensions.Options.Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
        new System.Diagnostics.Metrics.Meter("two-service-origin"), Microsoft.Extensions.Options.Options.Create(new RoutingOptions()),
        new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        Microsoft.Extensions.Options.Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Microsoft.Extensions.Options.Options.Create(new ClaimWorkerOptions()),
      timeProvider: provider.GetService<TimeProvider>());
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await inbox.WriteAsync(work, cts.Token);
      await inbox.Released(work.MessageId).WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
    if (!failures.All.IsEmpty) {
      throw new InvalidOperationException(
        $"the origin's dispatch worker failed the bundle: {string.Join("; ", failures.All.Select(f => f.Error))}");
    }
  }

  // The claim's emit chain over the children the commit left in the origin's inbox, as the consumer's arrivals are copied
  // (_storeOnConsumerAsync); returns the ids the origin's event store gained.
  private async Task<List<Guid>> _emitOnTheOriginAsync(IReadOnlyList<Guid> childIds) {
    Guid[] ids = [.. childIds];
    await using var conn = await _openAsync(Origin);
    var before = await _idsPresentAsync(conn, ids);
    var instanceId = (Guid)TrackedGuid.New();
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instanceId), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', @now, 4)",
      ("inst", instanceId), ("now", _clock));
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    var after = await _idsPresentAsync(conn, ids);
    return [.. after.Except(before)];
  }

  /// <summary>The bundle, as the origin's deserializer reads it off the wire.</summary>
  private sealed class BundleDeserializer(RedeliveryComposite bundle) : ILifecycleMessageDeserializer {
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => bundle;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => bundle;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => bundle;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => bundle;
  }

  /// <summary>The worker's inbox channel; <see cref="Released"/> completes when the worker releases a row, a signal it emits.</summary>
  private sealed class ReleasingInboxChannel : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _released = new();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) => _signal(messageId).TrySetResult();
    public Task Released(Guid messageId) => _signal(messageId).Task;
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
#pragma warning disable CS0067 // the worker subscribes; nothing here raises it
    public event Action? OnNewInboxWorkAvailable;
#pragma warning restore CS0067
    public void SignalNewInboxWorkAvailable() { }
    private TaskCompletionSource _signal(Guid messageId) =>
      _released.GetOrAdd(messageId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }

  /// <summary>A composite commits through the coordinator, never this channel.</summary>
  private sealed class UnusedCommitChannel : IInboxHandlerCommitChannel {
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("a composite's expansion commits through the coordinator, never the commit channel");
  }

  private sealed class RecordingFailures : IFailureChannel {
    public ConcurrentBag<MessageFailure> All { get; } = [];
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add(failure);
      return ValueTask.CompletedTask;
    }
  }
}
