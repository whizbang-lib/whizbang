// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3285: a schedule occurrence that cannot be handed to a receptor at all is never completed as delivered. The outbox
/// drain is its only delivery, so completing it would delete it and lose the work it was fired for. One whose payload the
/// serializer refuses is dead-lettered with its body at once, under the reasons an unreadable inbox message gets; one
/// whose payload could not be read for another cause, or that no receptor invoker is registered for, is reported failed
/// and retried. A message that is also sent is published whatever became of its payload. Each rule holds on the
/// single-row path and on the bulk path.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#an-occurrence-that-cannot-be-delivered</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private const string UNREGISTERED_TYPE = "Retired.ReminderDue, Retired.Contracts";

  /// <summary>An occurrence of a type this build has not registered, or of a registered one with a malformed payload.</summary>
  private static OutboxBatchRow _unreadableOccurrence(Guid messageId, Guid streamId, bool malformed) {
    var row = _occurrenceRow(messageId, streamId);
    if (!malformed) {
      return row with { MessageType = UNREGISTERED_TYPE };
    }
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"StreamId": "not-a-guid"}"""),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
    };
    return row with {
      MessageType = TypeNameFormatter.Format(typeof(ScheduledPrefixTruncate)),
      EventData = JsonSerializer.Serialize(envelope, _jsonOpts.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))),
    };
  }

  /// <summary>Drains one row on the path under test.</summary>
  private static async Task _drainAsync(OutboxDrainWorker worker, OutboxBatchRow row, bool bulk) {
    if (bulk) {
      await worker.PublishBulkAsync([row], CancellationToken.None);
    } else {
      await worker.PublishOneAsync(row, CancellationToken.None);
    }
    await worker.DetachedWork.DrainAsync(CancellationToken.None);
  }

  [Test]
  [Arguments(false, false, MessageFailureReason.SerializerRegistrationMissing)]
  [Arguments(false, true, MessageFailureReason.SerializerRegistrationMissing)]
  [Arguments(true, false, MessageFailureReason.SerializationError)]
  [Arguments(true, true, MessageFailureReason.SerializationError)]
  public async Task AnOccurrenceWhosePayloadIsRefused_IsDeadLettered_NeverCompletedAsync(
      bool malformed, bool bulk, MessageFailureReason expected) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore();
    var invoker = new CapturingReceptorInvoker();
    await using var sp = _servicesWith(invoker);
    IMessagePublishStrategy publish = bulk ? new BulkSuccessStrategy() : new PublishStrategy();
    var worker = _buildDirectCallWorker(failure, completion, publish, sp: sp, deadLetters: deadLetters);
    var messageId = (Guid)TrackedGuid.New();
    var row = _unreadableOccurrence(messageId, (Guid)TrackedGuid.New(), malformed);

    await _drainAsync(worker, row, bulk);

    await Assert.That(completion.AllIds).IsEmpty().Because("completing it would delete it with its work undone");
    var move = deadLetters.Moves.Single();
    await Assert.That(move.SourceTable).IsEqualTo(DeadLetterSourceTable.OUTBOX);
    await Assert.That(move.SourceId).IsEqualTo(messageId);
    await Assert.That(move.Reason).IsEqualTo(expected).Because("an unreadable inbox message is dead-lettered under the same reason");
    await Assert.That(move.Error!).Contains(messageId.ToString()).And.Contains(row.MessageType);
    await Assert.That(move.Error!).Contains(malformed ? "JsonException" : "Failed to resolve message type")
      .Because("the reason names the cause");
    await Assert.That(failure.All).IsEmpty().Because("the row is gone, so there is nothing left to retry");
    await Assert.That(invoker.Stages).IsEmpty();
  }

  /// <summary>A dead-lettered occurrence is settled, so the rows behind it on its stream go on in the same pass.</summary>
  [Test]
  public async Task ARefusedOccurrence_DoesNotHoldItsStream_OnceItIsDeadLetteredAsync() {
    var completion = new CompletionChannel();
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    var bulkWorker = _buildDirectCallWorker(new FailureChannel(), completion, bulk, sp: sp, deadLetters: new ScriptedDeadLetterStore());
    var singleWorker = _buildDirectCallWorker(new FailureChannel(), completion, new PublishStrategy(), sp: sp, deadLetters: new ScriptedDeadLetterStore());
    var stream = (Guid)TrackedGuid.New();
    var neighbor = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync(
      [_unreadableOccurrence((Guid)TrackedGuid.New(), stream, malformed: false), _row(neighbor, stream)], CancellationToken.None);
    var goesOn = await singleWorker.PublishOneAsync(
      _unreadableOccurrence((Guid)TrackedGuid.New(), stream, malformed: false), CancellationToken.None);

    await Assert.That(completion.AllIds).IsEquivalentTo([neighbor]);
    await Assert.That(goesOn).IsTrue().Because("false would stop the stream's drain at a row that is no longer there");
  }

  /// <summary>
  /// A read that failed for a cause of its own (a key store that did not answer) can succeed on the next attempt, so it is
  /// retried as an occurrence whose receptor failed is, and its stream waits for the retry.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnOccurrenceWhosePayloadCouldNotBeReadThisTime_IsReportedFailed_AndItsStreamWaitsAsync(bool bulk) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore();
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    IMessagePublishStrategy publish = bulk ? new BulkSuccessStrategy() : new PublishStrategy();
    var worker = _buildDirectCallWorker(
      failure, completion, publish, deserializer: new KeyStoreDownDeserializer(), sp: sp, deadLetters: deadLetters);
    var messageId = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var row = _occurrenceRow(messageId, stream);

    var goesOn = false;
    if (bulk) {
      await worker.PublishBulkAsync([row, _row((Guid)TrackedGuid.New(), stream)], CancellationToken.None);
    } else {
      goesOn = await worker.PublishOneAsync(row, CancellationToken.None);
    }

    await Assert.That(goesOn).IsFalse();
    await Assert.That(completion.AllIds).IsEmpty().Because("neither it nor the row behind it on its stream is completed");
    var reported = failure.All.Single();
    await Assert.That(reported.MessageId).IsEqualTo(messageId);
    await Assert.That(reported.Reason).IsEqualTo(MessageFailureReason.Unknown);
    await Assert.That(reported.Error).Contains(messageId.ToString()).And.Contains(row.MessageType).And.Contains("the key store did not answer");
    await Assert.That(deadLetters.Moves).IsEmpty().Because("the attempt limit decides, not this one failure");
  }

  /// <summary>Without a dead-letter store, or when its move fails, the row keeps its body and the attempt limit governs it.</summary>
  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task ARefusedOccurrence_ThatCannotBeDeadLettered_IsReportedFailedUnderItsReasonAsync(bool storeFails, bool bulk) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore { Throws = new InvalidOperationException("the dead-letter table is unavailable") };
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    IMessagePublishStrategy publish = bulk ? new BulkSuccessStrategy() : new PublishStrategy();
    var worker = _buildDirectCallWorker(failure, completion, publish, sp: sp, deadLetters: storeFails ? deadLetters : null);
    var messageId = (Guid)TrackedGuid.New();

    await _drainAsync(worker, _unreadableOccurrence(messageId, (Guid)TrackedGuid.New(), malformed: false), bulk);

    await Assert.That(completion.AllIds).IsEmpty();
    var reported = failure.All.Single();
    await Assert.That(reported.MessageId).IsEqualTo(messageId);
    await Assert.That(reported.Reason).IsEqualTo(MessageFailureReason.SerializerRegistrationMissing);
    await Assert.That(reported.Error).Contains(UNREGISTERED_TYPE);
  }

  [Test]
  public async Task AHostStoppingDuringTheMove_EndsThePass_AndReportsNothingAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    var worker = _buildDirectCallWorker(failure, completion, new PublishStrategy(), sp: sp,
      deadLetters: new ScriptedDeadLetterStore { Throws = new OperationCanceledException() });

    await Assert.That(async () => await worker.PublishOneAsync(
      _unreadableOccurrence((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), malformed: false), CancellationToken.None))
      .Throws<OperationCanceledException>();

    await Assert.That(failure.All).IsEmpty().Because("a stop is no failure of the message, which stays leased for the next claim");
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>The arrival is counted under its reason, and only when this instance moved the row.</summary>
  [Test]
  [Arguments(false, 1)]
  [Arguments(true, 0)]
  public async Task ARefusedOccurrence_IsCountedAsADeadLetter_UnlessAnotherInstanceTookTheRowAsync(bool rowAlreadyGone, int counted) {
    using var meters = new TestMeterFactory();
    var added = new ConcurrentBag<(long Value, string? Table, string? Reason)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Name == "whizbang.dead_letters.added" && meters.CreatedMeters.Contains(instrument.Meter)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      var byKey = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
      added.Add((value, byKey.GetValueOrDefault("source_table"), byKey.GetValueOrDefault("reason")));
    });
    listener.Start();
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    var worker = _buildDirectCallWorker(failure, completion, new PublishStrategy(), sp: sp,
      deadLetters: new ScriptedDeadLetterStore { RowAlreadyGone = rowAlreadyGone },
      dlqMetrics: new DeadLetterMetrics(new WhizbangMetrics(meters)));

    await worker.PublishOneAsync(
      _unreadableOccurrence((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), malformed: false), CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(added.Count(a => a.Value == 1 && a.Table == DeadLetterSourceTable.OUTBOX
        && a.Reason == nameof(MessageFailureReason.SerializerRegistrationMissing))).IsEqualTo(counted);
    await Assert.That(failure.All).IsEmpty();
    await Assert.That(completion.AllIds).IsEmpty();
  }

  /// <summary>With no receptor invoker registered nothing can receive it either: the same silent loss, reported the same way.</summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnOccurrence_WithNoReceptorInvokerRegistered_IsReportedFailed_NotCompletedAsync(bool bulk) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore();
    await using var sp = new ServiceCollection().BuildServiceProvider();
    IMessagePublishStrategy publish = bulk ? new BulkSuccessStrategy() : new PublishStrategy();
    var worker = _buildDirectCallWorker(
      failure, completion, publish, deserializer: new PassthroughDeserializer(), sp: sp, deadLetters: deadLetters);
    var messageId = (Guid)TrackedGuid.New();
    var row = _occurrenceRow(messageId, (Guid)TrackedGuid.New());

    await _drainAsync(worker, row, bulk);

    await Assert.That(completion.AllIds).IsEmpty();
    var reported = failure.All.Single();
    await Assert.That(reported.MessageId).IsEqualTo(messageId);
    await Assert.That(reported.Error).Contains(nameof(IReceptorInvoker)).And.Contains(row.MessageType).And.Contains(messageId.ToString());
    await Assert.That(deadLetters.Moves).IsEmpty().Because("the message is sound; a host that registers the invoker delivers it");
  }

  /// <summary>
  /// A message with a destination is published and completed though its payload cannot be read here, or no invoker is
  /// registered, and nothing is reported: its transport delivers it. That holds for an occurrence that is also sent.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ASentMessage_IsPublishedWhateverBecameOfItsPayload_OnBothPathsAsync(bool unreadable) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore();
    var bulk = new BulkSuccessStrategy();
    var single = new PublishStrategy();
    await using var sp = unreadable ? _servicesWith(new CapturingReceptorInvoker()) : new ServiceCollection().BuildServiceProvider();
    ILifecycleMessageDeserializer? deserializer = unreadable ? null : new PassthroughDeserializer();
    var bulkWorker = _buildDirectCallWorker(failure, completion, bulk, deserializer: deserializer, sp: sp, deadLetters: deadLetters);
    var singleWorker = _buildDirectCallWorker(failure, completion, single, deserializer: deserializer, sp: sp, deadLetters: deadLetters);
    var ids = Enumerable.Range(0, 4).Select(_ => (Guid)TrackedGuid.New()).ToArray();
    static OutboxBatchRow sent(Guid id, bool occurrence) => _row(id, (Guid)TrackedGuid.New()) with {
      MessageType = UNREGISTERED_TYPE,
      Metadata = occurrence ? _occurrenceMetadata() : "{}",
    };

    await bulkWorker.PublishBulkAsync([sent(ids[0], false), sent(ids[1], true)], CancellationToken.None);
    await singleWorker.PublishOneAsync(sent(ids[2], false), CancellationToken.None);
    await singleWorker.PublishOneAsync(sent(ids[3], true), CancellationToken.None);

    await Assert.That(bulk.BatchCalls.Single().Select(w => w.MessageId)).IsEquivalentTo([ids[0], ids[1]]);
    await Assert.That(single.Published.Select(w => w.MessageId)).IsEquivalentTo([ids[2], ids[3]]);
    await Assert.That(completion.AllIds).IsEquivalentTo(ids);
    await Assert.That(failure.All).IsEmpty();
    await Assert.That(deadLetters.Moves).IsEmpty();
  }

  /// <summary>
  /// A readable occurrence whose type no receptor handles at the outbox stages is completed, as it always was: nothing in
  /// the service asked for it, so nothing is lost.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnOccurrenceNoReceptorHandles_IsCompleted_OnBothPathsAsync(bool bulk) {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var deadLetters = new ScriptedDeadLetterStore();
    var invoker = new CapturingReceptorInvoker();
    await using var sp = _servicesWith(invoker);
    IMessagePublishStrategy publish = bulk ? new BulkSuccessStrategy() : new PublishStrategy();
    var worker = _buildDirectCallWorker(failure, completion, publish, deserializer: new PassthroughDeserializer(), sp: sp,
      deadLetters: deadLetters, receptorRegistry: new NoReceptorsQuery());
    var messageId = (Guid)TrackedGuid.New();

    await _drainAsync(worker, _occurrenceRow(messageId, (Guid)TrackedGuid.New()), bulk);

    await Assert.That(invoker.Stages).IsEmpty();
    await Assert.That(completion.AllIds).IsEquivalentTo([messageId]);
    await Assert.That(failure.All).IsEmpty();
    await Assert.That(deadLetters.Moves).IsEmpty();
  }

  /// <summary>
  /// The log says what became of the occurrence: a dead-lettered one is the one dead-letter record, at Error with the
  /// serializer's exception; one that is retried, and a move that failed, are Warnings.
  /// </summary>
  [Test]
  public async Task AnOccurrenceThatIsNotDelivered_IsLogged_ByWhatBecameOfItAsync() {
    await using var sp = _servicesWith(new CapturingReceptorInvoker());
    async Task<(Guid Id, List<(LogLevel Level, string Message, Exception? Error)> Entries)> drainAsync(IDeadLetterStore deadLetters) {
      var logger = new CapturingLogger();
      var id = (Guid)TrackedGuid.New();
      await _drainAsync(
        _buildDirectCallWorker(new FailureChannel(), publish: new PublishStrategy(), sp: sp, logger: logger, deadLetters: deadLetters),
        _unreadableOccurrence(id, (Guid)TrackedGuid.New(), malformed: false), bulk: false);
      return (id, [.. logger.Entries.Where(e => e.Level >= LogLevel.Warning && e.Message.Contains(id.ToString(), StringComparison.Ordinal))]);
    }

    var moved = await drainAsync(new ScriptedDeadLetterStore());
    var moveFailed = await drainAsync(new ScriptedDeadLetterStore { Throws = new InvalidOperationException("the table is unavailable") });

    var record = moved.Entries.Single(e => e.Level == LogLevel.Error);
    await Assert.That(record.Message).Contains(UNREGISTERED_TYPE).And.Contains(nameof(MessageFailureReason.SerializerRegistrationMissing));
    await Assert.That(record.Error).IsNotNull();
    await Assert.That(moved.Entries.Any(e => e.Message.Contains("was not delivered", StringComparison.Ordinal))).IsFalse();

    await Assert.That(moveFailed.Entries.Any(e => e.Level == LogLevel.Error)).IsFalse().Because("it is retried, so it is not lost yet");
    await Assert.That(moveFailed.Entries.Count(e => e.Message.Contains("could not dead-letter schedule occurrence", StringComparison.Ordinal)
      && e.Error is InvalidOperationException)).IsEqualTo(1);
    await Assert.That(moveFailed.Entries.Count(e => e.Message.Contains("was not delivered", StringComparison.Ordinal)
      && e.Message.Contains(UNREGISTERED_TYPE, StringComparison.Ordinal))).IsEqualTo(1);
  }

  /// <summary>A service with no receptor for any type.</summary>
  private sealed class NoReceptorsQuery : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
  }

  /// <summary>Records the moves it is asked for, and answers them as scripted.</summary>
  private sealed class ScriptedDeadLetterStore : IDeadLetterStore {
    public ConcurrentQueue<(string SourceTable, Guid SourceId, MessageFailureReason Reason, string? Error)> Moves { get; } = new();

    public Exception? Throws { get; init; }

    public bool RowAlreadyGone { get; init; }

    public Task<Guid?> MoveAsync(
        Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason, string? errorText,
        Guid instanceId, string generation, CancellationToken ct = default) {
      Moves.Enqueue((sourceTable, sourceId, failureReason, errorText));
      if (Throws is not null) {
        return Task.FromException<Guid?>(Throws);
      }
      return Task.FromResult<Guid?>(RowAlreadyGone ? null : deadLetterId);
    }
  }

  /// <summary>A read that fails for a cause that is not the payload's.</summary>
  private sealed class KeyStoreDownDeserializer : ILifecycleMessageDeserializer {
    private static TimeoutException _failure() => new("the key store did not answer");
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => throw _failure();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => throw _failure();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => throw _failure();
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => throw _failure();
  }
}
