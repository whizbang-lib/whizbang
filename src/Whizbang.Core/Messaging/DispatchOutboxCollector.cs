// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Ambient (per-async-flow) buffer that diverts outbox writes away from the work-coordinator and into
/// an in-memory list, so the messages a receptor emits during one dispatch step can be committed in the
/// <em>same</em> transaction as that step's other effects instead of in a separate scope.
/// </summary>
/// <remarks>
/// <para>
/// Used by the composite pre-fanout hook (plans/composite-events-turnkey.md, Phase B): the dispatch
/// worker opens a collector, invokes the composite's <c>IReceptor&lt;TComposite&gt;</c>, and any event
/// the receptor publishes lands here instead of the outbox. The worker then folds the collected
/// messages into the single <c>HandlerCommitRequest</c> that also stores the fan-out children — so
/// pre-fanout side-effects and children commit all-or-nothing.
/// </para>
/// <para>
/// Backed by <see cref="AsyncLocal{T}"/> so it flows across the fresh DI scope that
/// <c>Dispatcher.PublishToOutboxAsync</c> opens (a scoped service would not be visible there). Inactive
/// by default: when no collector is open, <see cref="Current"/> is null and the dispatcher writes to the
/// outbox exactly as before — zero behavior change off the collecting path.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DispatchOutboxCollectorTests.cs</tests>
/// <docs>fundamentals/messaging/composite-events#pre-fanout</docs>
public sealed class DispatchOutboxCollector {
  private static readonly AsyncLocal<DispatchOutboxCollector?> _current = new();

  private readonly List<OutboxMessage> _collected = [];

  private DispatchOutboxCollector(DispatchOutboxCollector? outer) {
    Outer = outer;
  }

  /// <summary>The collector active on the current async flow, or null when outbox writes go through normally.</summary>
  public static DispatchOutboxCollector? Current => _current.Value;

  /// <summary>The messages diverted into this collector, in emission order.</summary>
  public IReadOnlyList<OutboxMessage> Collected => _collected;

  /// <summary>
  /// The collector that was active when this one opened, or null for the outermost: a nested step (a receptor that
  /// invokes another locally) holds its writes in its own collector while the step around it still holds its own, and
  /// both are the same open work. Whoever asks what the open work holds walks this chain, not just <see cref="Current"/>.
  /// </summary>
  /// <docs>fundamentals/perspectives/fold-on-read#pending-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelTests.cs:GetAsync_InANestedUnitOfWork_PassesWhatEveryHoldingUnitHolds_OutermostFirstAsync</tests>
  internal DispatchOutboxCollector? Outer { get; }

  /// <summary>
  /// The receptor whose handling holds its writes in this collector (#2782, #2783), or null when the collector is not a
  /// handling's or the receptor was not named. Named when the hold opens, or by generated local dispatch as it enters the
  /// receptor's body, so a report of what the work holds can say whose it is.
  /// </summary>
  internal string? ReceptorId { get; set; }

  /// <summary>
  /// Opens a collector on the current async flow. Outbox writes are buffered until the returned scope is
  /// disposed, which restores the previous collector (supporting nesting). Read <see cref="Collected"/>
  /// before disposing.
  /// </summary>
  public static CollectingScope BeginCollecting() {
    var previous = _current.Value;
    var collector = new DispatchOutboxCollector(previous);
    _current.Value = collector;
    return new CollectingScope(collector, previous);
  }

  /// <summary>Diverts one fully-built outbox message into the collector. Called by the dispatcher's outbox seam.</summary>
  public void Add(OutboxMessage message) {
    ArgumentNullException.ThrowIfNull(message);
    // #2659: the open handling's first event on a stream it read names the version it read.
    _collected.Add(StreamReads.Stamped(message));
  }

  /// <summary>
  /// Whether this collector holds the message <paramref name="messageId"/>. A held message is not written until the
  /// step that opened the collector ends, so nothing inside that step can see it applied (#2653).
  /// </summary>
  /// <param name="messageId">The message id to look for.</param>
  /// <returns><see langword="true"/> when it is held.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Sync/PerspectiveSyncAwaiterHeldWritesTests.cs</tests>
  internal bool HoldsMessage(Guid messageId) => _collected.Exists(m => m.MessageId == messageId);

  /// <summary>Whether this collector holds a message on stream <paramref name="streamId"/> (#2653).</summary>
  /// <param name="streamId">The stream id to look for.</param>
  /// <returns><see langword="true"/> when a message on that stream is held.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Sync/PerspectiveSyncAwaiterHeldWritesTests.cs</tests>
  internal bool HoldsStream(Guid streamId) => _collected.Exists(m => m.StreamId is { } held && held == streamId);

  /// <summary>
  /// Throws when a lens read of the row <paramref name="id"/> found nothing because the write that creates it is still held
  /// by the open unit of work (#2783). A receptor handling's outbox writes are written only when its receptor returns (so a
  /// refusal can drop them), so a row the handling creates cannot exist inside it: a read for it finds nothing, and a poll
  /// for it waits out its whole timeout. The read fails at once instead, naming the receptor and the held message. Every
  /// collector the open work holds writes in is asked, so a receptor invoked locally sees what the one around it holds.
  /// Outside a handling, or when nothing held is on that stream, it returns and the read's "not found" stands.
  /// </summary>
  /// <remarks>Called by every lens read by id that finds nothing; a read that finds its row is never refused.</remarks>
  /// <param name="id">The id the read looked for: the row's stream id.</param>
  /// <param name="modelType">The read model the read looked in.</param>
  /// <exception cref="ArgumentNullException"><paramref name="modelType"/> is null.</exception>
  /// <exception cref="InvalidOperationException">The open unit of work holds a write on stream <paramref name="id"/>.</exception>
  /// <docs>fundamentals/receptors/command-refusal#reading-what-the-receptor-wrote</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LensReadOfAHeldWriteTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWriteReadTests.cs</tests>
  public static void ThrowIfReadMissesAHeldWrite(Guid id, Type modelType) {
    ArgumentNullException.ThrowIfNull(modelType);
    for (var holding = Current; holding is not null; holding = holding.Outer) {
      if (holding._collected.Find(m => m.StreamId == id) is { } held) {
        var who = holding.ReceptorId is { } receptor ? $"Receptor {receptor}" : "A receptor";
        throw new InvalidOperationException(
          $"{who} read {TypeNameFormatter.ForLog(modelType)} {id} through a lens and found nothing, but the write that creates it " +
          $"is still held: its handling holds {held.MessageType} {held.MessageId} on stream {id}. A receptor's outbox writes " +
          "are written only when it returns (so a refusal can drop them), so the row cannot exist inside the receptor and " +
          "waiting for it can never succeed. Read it after the receptor returns (at PostAllPerspectivesInline, or in the " +
          "caller), use the state the receptor computed, or do long work as one handling per item, chained by events.");
      }
    }
  }

  /// <summary>
  /// Names <paramref name="version"/> on the open work's first held event on <paramref name="streamId"/> (#2659), looking
  /// through every collector the work holds writes in, outermost first.
  /// </summary>
  /// <param name="streamId">The stream read.</param>
  /// <param name="version">The version read.</param>
  /// <returns><see langword="true"/> when an event on the stream was held, whether or not it already named a version.</returns>
  internal bool TryNameVersionOnFirstHeldEvent(Guid streamId, long version) {
    if (Outer?.TryNameVersionOnFirstHeldEvent(streamId, version) == true) {
      return true;
    }
    var index = _collected.FindIndex(m => m.IsEvent && m.StreamId == streamId);
    if (index < 0) {
      return false;
    }
    if (_collected[index].ExpectedStreamVersion is null) {
      _collected[index] = _collected[index] with { ExpectedStreamVersion = version };
    }
    return true;
  }

  /// <summary>Disposable handle for an open collector. Disposing restores the previously-active collector.</summary>
  public readonly struct CollectingScope : IDisposable {
    private readonly DispatchOutboxCollector? _previous;

    internal CollectingScope(DispatchOutboxCollector collector, DispatchOutboxCollector? previous) {
      Collector = collector;
      _previous = previous;
    }

    /// <summary>The collector this scope opened.</summary>
    public DispatchOutboxCollector Collector { get; }

    /// <inheritdoc />
    public void Dispose() => _current.Value = _previous;
  }
}
