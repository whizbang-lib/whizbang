// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Exceptions;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3079: a receiver whose security policy requires a context refuses a message that carries none. The refusal is
/// deterministic for the stored envelope, so it is dead-lettered at once under a reason of its own
/// (<see cref="MessageFailureReason.SecurityContextRequired"/>) and held for review, never filed as
/// MaxAttemptsExceeded after the attempts bound retried it, and never re-driven by recovery.
/// </summary>
/// <docs>fundamentals/security/message-security#exceptions</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class InboxDispatchWorkerSecurityContextRequiredTests {

  [Test]
  public async Task AMissingRequiredContext_DeadLettersAsSecurityContextRequired_NotMaxAttemptsAsync() {
    var h = new Harness(new RefusingProvider());
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    var (sourceTable, sourceId, reason, errorText) = h.DeadLetters.Moves.Single();
    await Assert.That(sourceId).IsEqualTo(work.MessageId);
    await Assert.That(sourceTable).IsEqualTo(DeadLetterSourceTable.INBOX);
    await Assert.That(reason).IsEqualTo(MessageFailureReason.SecurityContextRequired)
      .Because("a refusal for a missing context is told apart from an exhausted retry budget");
    await Assert.That(errorText).Contains("Security context is required");
    await Assert.That(h.Failures.All).IsEmpty()
      .Because("the first refusal is terminal: failing the attempt would retry a refusal that cannot change");
    await Assert.That(h.Commits.All).IsEmpty()
      .Because("no receptor ran, so the row is never completed as processed");
    await Assert.That(h.Inbox.Released).Contains(work.MessageId);
  }

  [Test]
  public async Task AMissingRequiredContext_WithNoDeadLetterStore_FailsTheAttemptUnderItsOwnReasonAsync() {
    var h = new Harness(new RefusingProvider(), deadLetters: NullDeadLetterStore.Instance);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    var failure = h.Failures.All.Single();
    await Assert.That(failure.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(failure.Reason).IsEqualTo(MessageFailureReason.SecurityContextRequired);
    await Assert.That(h.Commits.All).IsEmpty();
  }

  [Test]
  public async Task ClassifyHandlerFailure_ASecurityContextRefusal_IsSecurityContextRequiredAsync() {
    var refusal = new SecurityContextRequiredException(typeof(string));

    await Assert.That(InboxDispatchWorker.ClassifyHandlerFailure(refusal)).IsEqualTo(MessageFailureReason.SecurityContextRequired);
    await Assert.That(InboxDispatchWorker.ClassifyHandlerFailure(new InvalidOperationException("wrapped", refusal)))
      .IsEqualTo(MessageFailureReason.SecurityContextRequired)
      .Because("a handler that wraps the refusal still failed for the missing context");
  }

  // ------------------------------------------------------------------------------------------

  /// <summary>The strict policy's refusal, as the default provider raises it for an envelope with no scope.</summary>
  private sealed class RefusingProvider : IMessageSecurityContextProvider {
    public ValueTask<IScopeContext?> EstablishContextAsync(
        IMessageEnvelope envelope, IServiceProvider scopedProvider, CancellationToken cancellationToken = default) =>
      throw new SecurityContextRequiredException(typeof(string));
  }

  private static InboxWork _work() {
    var messageId = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Consumer.Contracts.UnscopedCommand, Consumer.Contracts",
      StreamId = (Guid)TrackedGuid.New(),
      PartitionNumber = 1,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };
  }

  private sealed class Harness {
    public CapturingCommitChannel Commits { get; } = new();
    public CapturingFailureChannel Failures { get; } = new();
    public CapturingDeadLetterStore DeadLetters { get; } = new();
    public ReleasingInboxChannelWriter Inbox { get; } = new();
    public ConcurrentQueue<(LogLevel Level, string Message, int EventId, Exception? Exception)> Logs { get; } = new();
    public InboxDispatchWorker Worker { get; }

    public Harness(IMessageSecurityContextProvider provider, IDeadLetterStore? deadLetters = null) {
      var services = new ServiceCollection();
      services.AddSingleton(provider);
      var sp = services.BuildServiceProvider();
      Worker = new InboxDispatchWorker(
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new FakeInstanceProvider(),
        inboxChannelWriter: Inbox,
        handlerCommitChannel: Commits,
        failureChannel: Failures,
        options: Options.Create(new InboxDispatchWorkerOptions()),
        coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
        logger: new RecordingLogger(Logs),
        integrityOptions: Options.Create(new StreamIntegrityOptions()),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
        leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        deadLetterStore: deadLetters ?? DeadLetters,
        generationProvider: new DefaultGenerationProvider(),
        claimOptions: Options.Create(new ClaimWorkerOptions()));
    }
  }

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "consumer-svc";
    public string HostName => "consumer-host";
    public int ProcessId => 12;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class ReleasingInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ConcurrentQueue<Guid> Released { get; } = new();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) => Released.Enqueue(messageId);
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class CapturingCommitChannel : IInboxHandlerCommitChannel {
    public ConcurrentQueue<HandlerCommitRequest> All { get; } = new();
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Enqueue(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class CapturingFailureChannel : IFailureChannel {
    public ConcurrentQueue<MessageFailure> All { get; } = new();
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Enqueue(failure);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class CapturingDeadLetterStore : IDeadLetterStore {
    public ConcurrentQueue<(string SourceTable, Guid SourceId, MessageFailureReason Reason, string? ErrorText)> Moves { get; } = new();
    public Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId,
        MessageFailureReason failureReason, string? errorText, Guid instanceId, string generation, CancellationToken ct = default) {
      Moves.Enqueue((sourceTable, sourceId, failureReason, errorText));
      return Task.FromResult<Guid?>(deadLetterId);
    }
  }

  private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message, int EventId, Exception? Exception)> entries) : ILogger<InboxDispatchWorker> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      => entries.Enqueue((logLevel, formatter(state, exception), eventId.Id, exception));
  }

}
