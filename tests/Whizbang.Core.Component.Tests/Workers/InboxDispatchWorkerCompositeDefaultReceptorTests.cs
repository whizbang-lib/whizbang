// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A receptor with no <c>[FireAt]</c> for a composite message handles a received composite before it is split (#3427).
/// A composite's inbox row never runs the ordinary stage pairs: the step that runs before the split fires the
/// composite's inline stages and nothing else, so a receptor registered at the two default stages
/// (<see cref="LifecycleStage.LocalImmediateInline"/> and <see cref="LifecycleStage.PostInboxDetached"/>) never ran
/// for a received composite at all. It now runs there with the inline PostInbox stage, as it does for an ordinary
/// received message, through the same recognition (<see cref="DefaultReceptorRegistration"/>).
/// </summary>
/// <remarks>
/// <para>
/// The design choices locked here: the order is PreInboxInline, the receptors at PostInboxInline, then the default
/// ones, all before the split; the receptor runs once per successful delivery; a failure commits nothing, is reported,
/// and the retry runs the step again and stores the children once; what the step's receptors wrote or decided on a
/// failed attempt is not kept, and the retry decides again; the detached stages and
/// <see cref="LifecycleStage.ImmediateDetached"/> are not part of a composite's handling, as before; a child is an
/// ordinary received message, with its own receptors.
/// </para>
/// <para>
/// The worker, the receptor invoker and the stage tracker are the real ones and share one registry, as a host's do; the
/// coordinator, the commit channel and the failure channel record. Every assertion follows an awaited dispatch and the
/// worker's detached work.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DefaultReceptorRegistration.cs</code-under-test>
/// <docs>fundamentals/messaging/composite-events#pre-fanout-hook</docs>
[Category("Workers")]
public class InboxDispatchWorkerCompositeDefaultReceptorTests {
  private sealed record StockCounted(string Sku) : IEvent;
  private sealed record StockMoved(string Sku) : IEvent;
  private sealed class StockBatch(params IMessage[] inner) : ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => inner;
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ADefaultReceptorOfAComposite_RunsOnce_BeforeTheCompositeIsSplitAsync(bool compiledLookupKnowsTheType) {
    // The compiled stage lookup lists a generated default receptor's type at PostInboxDetached, never at an inline
    // stage; a registration made at runtime is known to the registry alone. Either way the receptor handles the composite.
    var harness = new Harness(compiledLookupKnowsTheType);
    var runs = 0;
    int? commitsSeenByTheReceptor = null;
    harness.RegisterDefault<StockBatch>("batch-handler", h => {
      runs++;
      commitsSeenByTheReceptor = h.Coordinator.Commits.Count;
    });

    await harness.DispatchCompositeAsync(attempt: 1);

    await Assert.That(runs).IsEqualTo(1)
      .Because("a receptor with no [FireAt] handles a received composite, once, as it handles any received message");
    await Assert.That(commitsSeenByTheReceptor).IsEqualTo(0)
      .Because("it runs before the split: no child exists until the expansion's commit");
    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.InboxCompletion.MessageId).IsEqualTo(harness.CompositeId);
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
    await Assert.That(harness.Failures.All).IsEmpty();
    await Assert.That(harness.CommitChannel.All).IsEmpty();
  }

  [Test]
  public async Task TheInlineStagesOfAComposite_RunInOrder_ThenTheDefaultReceptors_ThenTheSplitAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    harness.RegisterDefault<StockBatch>("default-1", _ => fired.Add("default-1"));
    harness.Register<StockBatch>(LifecycleStage.PostInboxInline, "inline", _ => fired.Add("PostInboxInline"));
    harness.Register<StockBatch>(LifecycleStage.PreInboxInline, "pre", _ => fired.Add("PreInboxInline"));
    harness.RegisterDefault<StockBatch>("default-2", h => fired.Add($"default-2 (commits: {h.Coordinator.Commits.Count})"));
    // Unchanged: a composite's handling has no detached stage and no ImmediateDetached; its children's handling has.
    harness.Register<StockBatch>(LifecycleStage.PreInboxDetached, "pre-detached", _ => fired.Add("PreInboxDetached"));
    harness.Register<StockBatch>(LifecycleStage.PostInboxDetached, "post-detached", _ => fired.Add("PostInboxDetached"));
    harness.Register<StockBatch>(LifecycleStage.ImmediateDetached, "immediate", _ => fired.Add("ImmediateDetached"));

    await harness.DispatchCompositeAsync(attempt: 1);

    await Assert.That(string.Join(",", fired))
      .IsEqualTo("PreInboxInline,PostInboxInline,default-1,default-2 (commits: 0)");
    await Assert.That(harness.Coordinator.Commits).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ADefaultReceptorOfAComposite_ThatThrowsOnce_IsRetried_AndTheChildrenAreStoredOnceAsync() {
    var harness = new Harness();
    var runs = 0;
    harness.RegisterDefault<StockBatch>("batch-handler", _ => {
      if (++runs == 1) {
        throw new InvalidOperationException("the batch handler failed");
      }
    });

    await harness.DispatchCompositeAsync(attempt: 1);

    await Assert.That(harness.Coordinator.Commits).IsEmpty()
      .Because("a composite whose handler failed is not split: no child is stored and its row is not completed");
    await Assert.That(harness.CommitChannel.All).IsEmpty();
    var failure = harness.Failures.All.Single();
    await Assert.That(failure.MessageId).IsEqualTo(harness.CompositeId);
    await Assert.That(failure.Error).Contains("the batch handler failed");

    await harness.DispatchCompositeAsync(attempt: 2);

    await Assert.That(runs).IsEqualTo(2).Because("the retry runs the receptor that failed");
    await Assert.That(harness.Failures.All).Count().IsEqualTo(1).Because("only the first attempt failed");
    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored);
    await Assert.That(commit.NewInboxMessages!.Select(child => child.MessageId)).IsEquivalentTo(harness.DerivedChildIds())
      .Because("the children are stored once, under the ids every expansion of this composite derives");
  }

  [Test]
  public async Task ADefaultReceptorOfAComposite_ThatAlwaysThrows_IsFailedEachAttempt_AndEndsAtTheAttemptCapAsync() {
    var harness = new Harness(maxInboxAttempts: 2);
    var runs = 0;
    harness.RegisterDefault<StockBatch>("batch-handler", _ => {
      runs++;
      throw new InvalidOperationException("the batch handler failed");
    });

    await harness.DispatchCompositeAsync(attempt: 1);
    await harness.DispatchCompositeAsync(attempt: 2);

    await Assert.That(runs).IsEqualTo(2);
    await Assert.That(harness.Failures.All).Count().IsEqualTo(2).Because("each failed attempt is recorded against the row");
    await Assert.That(harness.CommitChannel.All).IsEmpty();

    await harness.DispatchCompositeAsync(attempt: 3);

    await Assert.That(runs).IsEqualTo(2).Because("a row past its attempt cap is ended without being handled again");
    var terminal = harness.CommitChannel.All.Single();
    await Assert.That(terminal.InboxCompletion.MessageId).IsEqualTo(harness.CompositeId);
    await Assert.That(terminal.NewInboxMessages).IsNull();
    await Assert.That(harness.Coordinator.Commits).IsEmpty().Because("a composite that never handled is never split");
  }

  [Test]
  public async Task WhatADefaultReceptorOfACompositeWrote_CommitsWithTheSplit_AndAFailedAttemptsWriteIsNotKeptAsync() {
    var harness = new Harness();
    var written = new List<OutboxMessage>();
    harness.RegisterDefault<StockBatch>("batch-handler", _ => {
      var message = _outboxMessage();
      written.Add(message);
      DispatchOutboxCollector.Current!.Add(message);
      if (written.Count == 1) {
        throw new InvalidOperationException("the batch handler failed after it wrote");
      }
    });

    await harness.DispatchCompositeAsync(attempt: 1);
    await harness.DispatchCompositeAsync(attempt: 2);

    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.NewOutboxMessages!.Select(m => m.MessageId)).IsEquivalentTo([written[1].MessageId])
      .Because("the receptor's write commits with the children, all or nothing; the failed attempt's write went nowhere");
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
  }

  [Test]
  public async Task ADefaultReceptorOfAComposite_DecidesTheSplitAsync() {
    var harness = new Harness();
    harness.RegisterDefault<StockBatch>("batch-handler", _ => DispatchFanoutControl.Set(FanoutDirective.Skip));

    await harness.DispatchCompositeAsync(attempt: 1);

    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(0)
      .Because("the receptor runs inside the step that decides the split, so its directive is honored");
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored);
  }

  [Test]
  public async Task WhenADefaultReceptorOfACompositeFails_TheEarlierInlineStage_RunsAgainOnTheRetry_SoItsWriteAndDirectiveAreNotLostAsync() {
    // What the step's receptors wrote and decided is held until the split commits. A stage that succeeded on a failed
    // attempt therefore has not taken effect, and the retry runs it again: skipped as already fired, its write would
    // never commit and the retry would split a composite it had said to skip.
    var harness = new Harness();
    var written = new List<OutboxMessage>();
    var runs = 0;
    harness.Register<StockBatch>(LifecycleStage.PreInboxInline, "pre", _ => {
      var message = _outboxMessage();
      written.Add(message);
      DispatchOutboxCollector.Current!.Add(message);
      DispatchFanoutControl.Set(FanoutDirective.Skip);
    });
    harness.RegisterDefault<StockBatch>("batch-handler", _ => {
      if (++runs == 1) {
        throw new InvalidOperationException("the batch handler failed");
      }
    });

    await harness.DispatchCompositeAsync(attempt: 1);
    await harness.DispatchCompositeAsync(attempt: 2);

    await Assert.That(written).Count().IsEqualTo(2).Because("the PreInboxInline stage runs again with the step it belongs to");
    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.NewOutboxMessages!.Select(m => m.MessageId)).IsEquivalentTo([written[1].MessageId]);
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(0).Because("the directive the earlier stage set is set again on the retry");
  }

  [Test]
  public async Task WhenTheSplitsCommitFails_TheRetryRunsTheStepAgain_AndStoresTheChildrenAndTheWriteOnceAsync() {
    var harness = new Harness();
    harness.Coordinator.FailFirstCommitWith = new InvalidOperationException("the commit failed");
    var written = new List<OutboxMessage>();
    harness.RegisterDefault<StockBatch>("batch-handler", _ => {
      var message = _outboxMessage();
      written.Add(message);
      DispatchOutboxCollector.Current!.Add(message);
    });

    await harness.DispatchCompositeAsync(attempt: 1);

    await Assert.That(harness.Coordinator.Commits).IsEmpty();
    await Assert.That(harness.Failures.All).Count().IsEqualTo(1).Because("the failed commit is recorded against the row");

    await harness.DispatchCompositeAsync(attempt: 2);

    await Assert.That(written).Count().IsEqualTo(2)
      .Because("nothing of the first attempt committed, so the delivery had not succeeded and the receptor handles it again");
    var commit = harness.Coordinator.Commits.Single();
    await Assert.That(commit.NewOutboxMessages!.Select(m => m.MessageId)).IsEquivalentTo([written[1].MessageId]);
    await Assert.That(commit.NewInboxMessages!.Select(child => child.MessageId)).IsEquivalentTo(harness.DerivedChildIds());
  }

  [Test]
  public async Task AChildOfAComposite_IsAnOrdinaryReceivedMessage_ItsOwnDefaultReceptorHandlesItOnceAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    harness.RegisterDefault<StockBatch>("batch-handler", _ => fired.Add("batch"));
    harness.RegisterDefault<StockCounted>("counted-handler", h => fired.Add($"counted (completions: {h.CommitChannel.All.Count})"));

    await harness.DispatchCompositeAsync(attempt: 1);
    var children = harness.Coordinator.Commits.Single().NewInboxMessages!;
    foreach (var child in children) {
      await harness.DispatchChildAsync(child);
    }

    await Assert.That(string.Join(",", fired)).IsEqualTo("batch,counted (completions: 0)")
      .Because("the composite's receptor handles the composite and never a child; a child's receptor handles the child, before its row's completion is queued");
    await Assert.That(harness.CommitChannel.All.Select(c => c.InboxCompletion.MessageId)).IsEquivalentTo(children.Select(c => c.MessageId))
      .Because("each child completes as any received message does, with or without a receptor");
    await Assert.That(harness.Failures.All).IsEmpty();
  }

  private static OutboxMessage _outboxMessage() {
    var id = (Guid)TrackedGuid.New();
    return new OutboxMessage {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] },
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.BatchReceived, TestApp]], Whizbang.Core",
      MessageType = "TestApp.BatchReceived, TestApp",
    };
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed class Harness {
    private readonly StageRegistry _registry = new();
    private readonly IMessage[] _inner = [new StockCounted("sku-1"), new StockMoved("sku-2")];
    public InboxDispatchWorker Worker { get; }

    public Harness(bool compiledLookupKnowsTheType = true, int? maxInboxAttempts = null) {
      var composite = new StockBatch(_inner);
      var services = new ServiceCollection();
      // One tracker for the process, as a host registers it: what a retry in the same process is deduplicated against.
      services.AddSingleton(new LifecycleStageTracker());
      services.AddSingleton<IEnvelopeSerializer>(new TypeNamingEnvelopeSerializer());
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(_registry, sp));
      services.AddScoped<IWorkCoordinator>(_ => Coordinator);
      var sp = services.BuildServiceProvider();
      IReceptorRegistryQuery compiled = compiledLookupKnowsTheType ? new DefaultStagesOnlyQuery() : new NoCompiledReceptors();
      Worker = new InboxDispatchWorker(
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new FakeServiceInstanceProvider(),
        inboxChannelWriter: new NullInboxChannelWriter(),
        handlerCommitChannel: CommitChannel,
        failureChannel: Failures,
        options: Options.Create(new InboxDispatchWorkerOptions { Enabled = true, MaxInboxAttempts = maxInboxAttempts }),
        coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
        logger: NullLogger<InboxDispatchWorker>.Instance,
        integrityOptions: Options.Create(new StreamIntegrityOptions()),
        lifecycleMessageDeserializer: new ByTypeNameDeserializer([composite, .. _inner]),
        leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
        leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
        receptorRegistry: compiled,
        discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
          new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
          Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
        // The registry the invoker reads, as in a host: one singleton answers both.
        runtimeReceptorRegistry: _registry,
        deadLetterStore: NullDeadLetterStore.Instance,
        generationProvider: new DefaultGenerationProvider(),
        claimOptions: Options.Create(new ClaimWorkerOptions()));
    }

    public Guid CompositeId { get; } = (Guid)TrackedGuid.New();
    public RecordingCoordinator Coordinator { get; } = new();
    public RecordingFailureChannel Failures { get; } = new();
    public RecordingCommitChannel CommitChannel { get; } = new();

    public void Register<TMessage>(LifecycleStage stage, string id, Action<Harness> body) =>
      _registry.Add(stage, _receptor(typeof(TMessage), id, body));

    /// <summary>Registers a receptor as the generator registers one with no [FireAt]: one id at both default stages.</summary>
    public void RegisterDefault<TMessage>(string id, Action<Harness> body) {
      var receptor = _receptor(typeof(TMessage), id, body);
      _registry.Add(LifecycleStage.LocalImmediateInline, receptor);
      _registry.Add(LifecycleStage.PostInboxDetached, receptor);
    }

    private ReceptorInfo _receptor(Type messageType, string id, Action<Harness> body) =>
      new(messageType, id, (_, _, _, _, _) => {
        body(this);
        return ValueTask.FromResult<object?>(null);
      });

    /// <summary>The ids every expansion of this composite derives for its children.</summary>
    public IReadOnlyList<Guid> DerivedChildIds() =>
      [.. _inner.Select((inner, ordinal) => CompositeChildIdentity.ForChild(CompositeId, ordinal, inner.GetType()))];

    /// <summary>
    /// Dispatches the composite's row as one claim of it would: a row read again for a retry is a new envelope with the
    /// same id. Returns once the dispatch and every detached stage it started have ended.
    /// </summary>
    public Task DispatchCompositeAsync(int attempt) =>
      _dispatchAsync(new InboxWork {
        MessageId = CompositeId,
        Envelope = new MessageEnvelope<JsonElement> {
          MessageId = MessageId.From(CompositeId),
          Payload = JsonElement.Parse("{}"),
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
          Hops = [],
        },
        MessageType = typeof(StockBatch).AssemblyQualifiedName!,
        Attempts = attempt,
        Status = MessageProcessingStatus.Stored,
      });

    /// <summary>Dispatches a child the expansion stored, as the claim of its inbox row would.</summary>
    public Task DispatchChildAsync(InboxMessage child) =>
      _dispatchAsync(new InboxWork {
        MessageId = child.MessageId,
        Envelope = child.Envelope,
        MessageType = child.MessageType,
        Attempts = 1,
        Status = MessageProcessingStatus.Stored,
      });

    private async Task _dispatchAsync(InboxWork work) {
      await Worker.DispatchQueuedAsync(work, CancellationToken.None);
      await Worker.DetachedWork.DrainAsync(CancellationToken.None);
    }
  }

  /// <summary>
  /// The compiled stage lookup of a service whose receptors have no [FireAt]: it lists them at the default stages and
  /// at no inline inbox stage.
  /// </summary>
  private sealed class DefaultStagesOnlyQuery : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) =>
      stage is LifecycleStage.LocalImmediateInline or LifecycleStage.PostInboxDetached;
    public bool HasInboxHandler(string messageType) => true;
    public bool HasAnyConsumer(string messageType) => true;
  }

  /// <summary>A compiled stage lookup that knows no receptor, as for a type only runtime registrations handle.</summary>
  private sealed class NoCompiledReceptors : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
  }

  /// <summary>Answers each row with the instance of the type its message type names.</summary>
  private sealed class ByTypeNameDeserializer(IReadOnlyList<object> messages) : ILifecycleMessageDeserializer {
    private object _for(string messageTypeName) =>
      messages.First(message => messageTypeName.StartsWith(message.GetType().FullName!, StringComparison.Ordinal));
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => throw new NotSupportedException();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => throw new NotSupportedException();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => _for(messageTypeName);
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => _for(messageTypeName);
  }

  /// <summary>Serializes a child's envelope under its payload's own type name, which is what its inbox row carries.</summary>
  private sealed class TypeNamingEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var typeName = envelope.Payload!.GetType().AssemblyQualifiedName!;
      var serialized = new MessageEnvelope<JsonElement> {
        DispatchContext = envelope.DispatchContext,
        MessageId = envelope.MessageId,
        Payload = JsonElement.Parse("{}"),
        Hops = envelope.Hops?.ToList() ?? [],
      };
      return new SerializedEnvelope(serialized, $"Whizbang.Core.Observability.MessageEnvelope`1[[{typeName}]], Whizbang.Core", typeName);
    }
    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => throw new NotSupportedException();
  }

  private sealed class StageRegistry : IReceptorRegistry {
    private readonly Dictionary<(Type MessageType, LifecycleStage Stage), List<ReceptorInfo>> _byStage = [];

    public void Add(LifecycleStage stage, ReceptorInfo receptor) {
      lock (_byStage) {
        if (!_byStage.TryGetValue((receptor.MessageType, stage), out var list)) {
          list = [];
          _byStage[(receptor.MessageType, stage)] = list;
        }
        list.Add(receptor);
      }
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) {
      lock (_byStage) {
        return _byStage.TryGetValue((messageType, stage), out var list) ? [.. list] : [];
      }
    }

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  /// <summary>Records every expansion commit; can refuse the first.</summary>
  private sealed class RecordingCoordinator : IWorkCoordinator {
    private readonly List<HandlerCommitRequest> _commits = [];
    private int _calls;
    public Exception? FailFirstCommitWith { get; set; }
    public IReadOnlyList<HandlerCommitRequest> Commits { get { lock (_commits) { return [.. _commits]; } } }

    public Task CommitHandlerResultAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      if (Interlocked.Increment(ref _calls) == 1 && FailFirstCommitWith is { } failure) {
        throw failure;
      }
      lock (_commits) {
        _commits.Add(request);
      }
      return Task.CompletedTask;
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class RecordingFailureChannel : IFailureChannel {
    private readonly List<MessageFailure> _all = [];
    public IReadOnlyList<MessageFailure> All { get { lock (_all) { return [.. _all]; } } }

    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      lock (_all) {
        _all.Add(failure);
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class RecordingCommitChannel : IInboxHandlerCommitChannel {
    private readonly List<HandlerCommitRequest> _all = [];
    public IReadOnlyList<HandlerCommitRequest> All { get { lock (_all) { return [.. _all]; } } }

    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      lock (_all) {
        _all.Add(request);
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class NullInboxChannelWriter : IInboxChannelWriter {
    private readonly System.Threading.Channels.Channel<InboxWork> _channel = System.Threading.Channels.Channel.CreateUnbounded<InboxWork>();
    public System.Threading.Channels.ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }
}
