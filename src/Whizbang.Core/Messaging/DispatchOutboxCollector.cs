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
  private readonly Lock _gate = new();
  private bool _released;
  private int _lateWriteReported;

  private DispatchOutboxCollector(DispatchOutboxCollector? outer, string? heldBy, Type? heldMessageType) {
    Outer = outer;
    HeldBy = heldBy;
    HeldMessageType = heldMessageType;
  }

  /// <summary>
  /// The collector open on the current async flow, or null when outbox writes go through normally. A collector whose
  /// step ended is released (#2944) and is never the current one: work the step started and that outlives it still
  /// carries it, and sees the nearest unit still open around it instead, or none.
  /// </summary>
  public static DispatchOutboxCollector? Current => _nearestOpen(_current.Value);

  /// <summary>The messages diverted into this collector, in emission order.</summary>
  public IReadOnlyList<OutboxMessage> Collected => _collected;

  /// <summary>
  /// The collector that was open when this one opened, or null for the outermost: a nested step (a receptor that
  /// invokes another locally) holds its writes in its own collector while the step around it still holds its own, and
  /// both are the same open work. Whoever asks what the open work holds walks <see cref="OpenOuter"/>, not just
  /// <see cref="Current"/>.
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
  /// The nearest collector around this one that is still open: a step around this one may end first when this one runs
  /// in work it started (#2944), and what it held is written by then.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/StreamModelComponentTests.cs:GetAsync_InAUnitNestedInAReleasedOne_PassesOnlyTheOpenUnitsEventsAsync</tests>
  internal DispatchOutboxCollector? OpenOuter => _nearestOpen(Outer);

  /// <summary>The receptor whose handling opened this collector, or null for any other step.</summary>
  internal string? HeldBy { get; }

  /// <summary>The type of the message that handling handled, or null for any other step.</summary>
  internal Type? HeldMessageType { get; }

  /// <summary>Whether the step that opened this collector has ended and released what it held (#2944).</summary>
  internal bool IsReleased => Volatile.Read(ref _released);

  /// <summary>
  /// Opens a collector on the current async flow. Outbox writes are buffered until the returned scope is
  /// disposed, which releases the collector and restores the previous one (supporting nesting). Read what it held
  /// with <see cref="CollectingScope.Release"/>, or <see cref="Collected"/> once disposed.
  /// </summary>
  public static CollectingScope BeginCollecting() => BeginCollecting(heldBy: null, heldMessageType: null);

  /// <summary>Opens a collector for a receptor's handling, naming it for the write-after-release report (#2944).</summary>
  /// <param name="heldBy">The receptor whose handling holds the writes.</param>
  /// <param name="heldMessageType">The type of the message it handles.</param>
  /// <returns>The scope.</returns>
  internal static CollectingScope BeginCollecting(string? heldBy, Type? heldMessageType) {
    var previous = _current.Value;
    var collector = new DispatchOutboxCollector(_nearestOpen(previous), heldBy, heldMessageType);
    _current.Value = collector;
    return new CollectingScope(collector, previous);
  }

  /// <summary>
  /// Starts detached work, on the flow it runs on, with no collector (#2944). A detached lifecycle stage outlives the step
  /// that starts it and flows that step's context on purpose (its security context, its admission mark), but it is never
  /// part of that step's unit of work: its own handling holds and releases its writes, and opens its own reads rather
  /// than joining the step's (<see cref="StreamReads"/>). Called first thing in the detached task, so the step's own flow
  /// keeps its collector and its reads.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/DetachedStageHeldWritesTests.cs</tests>
  internal static void ClearForDetachedWork() {
    _current.Value = null;
    StreamReads.ClearForDetachedWork();
  }

  /// <summary>
  /// Diverts one fully-built outbox message into the collector, or, once it is released (#2944), into the nearest unit
  /// still open around it. Called by the dispatcher's outbox seam.
  /// </summary>
  /// <exception cref="InvalidOperationException">The collector is released and no unit around it is open: the message
  /// can only be written through the dispatcher, which writes it to the outbox.</exception>
  public void Add(OutboxMessage message) {
    ArgumentNullException.ThrowIfNull(message);
    // #2659: the open handling's first event on a stream it read names the version it read.
    if (!_holdFrom(this, StreamReads.Stamped(message)).Held) {
      throw new InvalidOperationException(
        $"The unit of work that collected outbox writes for {DescribeHolder()} has ended, and no unit around it is open. " +
        "Send or publish the message through the dispatcher, which writes it to the outbox.");
    }
  }

  /// <summary>
  /// Holds <paramref name="message"/> in the open work on this flow (#2944): the current collector, or, when work a step
  /// started outlives it, the nearest unit still open around the released one. Not held when nothing is open, and the
  /// caller writes it to the outbox, exactly as a write outside any unit.
  /// </summary>
  /// <param name="message">The built message, already stamped with the reads of the open handling.</param>
  /// <returns>Whether it was held, and the released collector it passed over first, if any.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Dispatcher/DispatcherWriteAfterReleaseTests.cs</tests>
  internal static HeldWrite Hold(OutboxMessage message) => _holdFrom(_current.Value, message);

  /// <summary>
  /// Holds each of <paramref name="messages"/> in this collector or the nearest open one around it, and returns those
  /// no unit took because every one around was released: the caller writes them to the outbox (#2944).
  /// </summary>
  /// <param name="messages">What an inner handling held, released into the unit around it.</param>
  /// <returns>The messages left for the outbox; empty when every one was held.</returns>
  internal IReadOnlyList<OutboxMessage> HoldAll(IReadOnlyList<OutboxMessage> messages) {
    List<OutboxMessage>? unheld = null;
    foreach (var message in messages) {
      if (!_holdFrom(this, StreamReads.Stamped(message)).Held) {
        (unheld ??= []).Add(message);
      }
    }
    return unheld ?? (IReadOnlyList<OutboxMessage>)[];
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
  /// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/Sync/PerspectiveSyncAwaiterHeldWritesComponentTests.cs</tests>
  internal bool HoldsStream(Guid streamId) => _collected.Exists(m => m.StreamId is { } held && held == streamId);

  /// <summary>
  /// Throws when a lens read of the row <paramref name="id"/> found nothing because the write that creates it is still held
  /// by the open unit of work (#2783). A receptor handling's outbox writes are written only when its receptor returns (so a
  /// refusal can drop them), so a row the handling creates cannot exist inside it: a read for it finds nothing, and a poll
  /// for it waits out its whole timeout. The read fails at once instead, naming the receptor and the held message. Every
  /// collector the open work holds writes in is asked, so a receptor invoked locally sees what the one around it holds; a
  /// collector whose step already ended and released its writes is not.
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
    // Released collectors are skipped (#2944): what a handling released is written, no longer held
    for (var holding = Current; holding is not null; holding = holding.OpenOuter) {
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
  /// through every collector the work still holds writes in, outermost first.
  /// </summary>
  /// <param name="streamId">The stream read.</param>
  /// <param name="version">The version read.</param>
  /// <returns><see langword="true"/> when an event on the stream was held, whether or not it already named a version.</returns>
  internal bool TryNameVersionOnFirstHeldEvent(Guid streamId, long version) {
    if (OpenOuter?.TryNameVersionOnFirstHeldEvent(streamId, version) == true) {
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

  /// <summary>
  /// A description of the handling that held this collector, for the write-after-release report: the receptor and the
  /// message it handled, or the step when no receptor named it.
  /// </summary>
  /// <returns>The description.</returns>
  internal string DescribeHolder() =>
    HeldBy is null ? "a local invoke or dispatch step" : $"{HeldBy} handling {TypeNameFormatter.ForLog(HeldMessageType!)}";

  /// <summary>
  /// Whether this is the first write this released collector passed on, so its report is made once (#2944). Every later
  /// write is still counted.
  /// </summary>
  /// <returns><see langword="true"/> the first time.</returns>
  internal bool FirstLateWrite() => Interlocked.Exchange(ref _lateWriteReported, 1) == 0;

  /// <summary>Releases the collector and hands over a snapshot of what it held: a later write never reaches it.</summary>
  private OutboxMessage[] _release() {
    lock (_gate) {
      _released = true;
      return [.. _collected];
    }
  }

  /// <summary>Releases the collector: from now on a write passes it by.</summary>
  private void _markReleased() {
    lock (_gate) {
      _released = true;
    }
  }

  /// <summary>Appends <paramref name="message"/> unless the collector is released.</summary>
  private bool _tryAppend(OutboxMessage message) {
    lock (_gate) {
      if (_released) {
        return false;
      }
      _collected.Add(message);
      return true;
    }
  }

  private static DispatchOutboxCollector? _nearestOpen(DispatchOutboxCollector? collector) {
    while (collector?.IsReleased == true) {
      collector = collector.Outer;
    }
    return collector;
  }

  private static HeldWrite _holdFrom(DispatchOutboxCollector? start, OutboxMessage message) {
    DispatchOutboxCollector? passed = null;
    for (var collector = start; collector is not null; collector = collector.Outer) {
      if (collector._tryAppend(message)) {
        return new HeldWrite(true, passed);
      }
      passed ??= collector;
    }
    return new HeldWrite(false, passed);
  }

  /// <summary>Where a write went: held by an open unit or not, and the released collector it passed over first.</summary>
  /// <param name="Held">Whether an open unit holds it; when not, the caller writes it to the outbox.</param>
  /// <param name="ReleasedCollector">The released collector the write was made under, or null when it was open.</param>
  internal readonly record struct HeldWrite(bool Held, DispatchOutboxCollector? ReleasedCollector);

  /// <summary>Disposable handle for an open collector. Disposing releases it and restores the previously-active collector.</summary>
  public readonly struct CollectingScope : IDisposable {
    private readonly DispatchOutboxCollector? _previous;

    internal CollectingScope(DispatchOutboxCollector collector, DispatchOutboxCollector? previous) {
      Collector = collector;
      _previous = previous;
    }

    /// <summary>The collector this scope opened.</summary>
    public DispatchOutboxCollector Collector { get; }

    /// <summary>
    /// Ends the step's collecting and hands over a snapshot of what it held (#2944): the collector is released, so a write
    /// that arrives later, from work the step started, goes to the nearest unit still open or through the outbox.
    /// </summary>
    /// <returns>What the collector held, in emission order.</returns>
    /// <tests>tests/Whizbang.Core.Component.Tests/Messaging/HeldWritesAfterReleaseTests.cs:Release_HandsOverASnapshot_NotTheCollectorsLiveListAsync</tests>
    internal IReadOnlyList<OutboxMessage> Release() => Collector._release();

    /// <inheritdoc />
    public void Dispose() {
      Collector._markReleased();
      _current.Value = _previous;
    }
  }
}
