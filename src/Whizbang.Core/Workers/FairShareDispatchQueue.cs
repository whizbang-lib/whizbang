// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// The inbox dispatch's slots, shared by two classes of work (#3007): fresh work, and re-taken work, a row claimed again
/// after its lease lapsed or its attempt failed. While both classes have work waiting, each is guaranteed its minimum share
/// of the slots and the rest go in arrival order; when one class has none, the other uses the slots, except that re-taken
/// work never takes the slots reserved for fresh work. A fresh row therefore never waits behind a slow re-taken one.
/// </summary>
/// <remarks>
/// <para>
/// The dispatch ran one first-in, first-out queue per consumer, chosen by stream. A set of re-taken rows whose handler
/// outran their lease sat at the heads of every queue, and each row queued behind them waited for the slow handler,
/// whatever its own class: interactive commands waited minutes behind events that had already lapsed once.
/// </para>
/// <para>
/// A stream's rows run one at a time and in the order they arrived, as the queues kept them. Each time a stream's turn
/// comes it waits in the class of the row it runs next, and that row counts against its class's slots until it is
/// completed. A stream that is never idle therefore cannot keep a class its first row gave it: its re-taken rows run as
/// re-taken work. Between streams, rows go in arrival order inside their class.
/// </para>
/// <para>
/// Re-taken work is capped at <see cref="Slots"/> minus <see cref="Reserved"/>; fresh work may use every slot. A slot is
/// never taken back from running work, so the reserve is what makes "fresh work is never behind a slow re-taken row" hold
/// rather than "fresh work gets the next slot to free". With one slot nothing can be reserved.
/// </para>
/// <para>Not thread-safe: the caller serializes every call. Plain collections, no reflection (AOT).</para>
/// </remarks>
/// <typeparam name="T">The queued item.</typeparam>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#fresh-and-re-taken-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FairShareDispatchQueueTests.cs</tests>
internal sealed class FairShareDispatchQueue<T> {
  private const int FRESH = 0;
  private const int RETAKEN = 1;
  private const int NONE = -1;

  private readonly Func<T, Guid> _streamOf;
  private readonly Func<T, bool> _isRetaken;
  private readonly Dictionary<Guid, StreamRows> _streams = [];
  private readonly PriorityQueue<StreamRows, long>[] _ready = [new(), new()];
  private readonly int[] _running = new int[2];
  private long _arrivals;
  private int _queued;
  private bool _inputEnded;

  /// <summary>Creates the queue.</summary>
  /// <param name="slots">Rows that may run at once. At least one.</param>
  /// <param name="minimumShare">The share of the slots each class is guaranteed while both have work: above zero, at most a half.</param>
  /// <param name="streamOf">The stream a row belongs to; rows of one stream run one at a time, in order.</param>
  /// <param name="isRetaken">Whether a row is re-taken work.</param>
  public FairShareDispatchQueue(int slots, double minimumShare, Func<T, Guid> streamOf, Func<T, bool> isRetaken) {
    ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumShare);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumShare, 0.5);
    ArgumentNullException.ThrowIfNull(streamOf);
    ArgumentNullException.ThrowIfNull(isRetaken);
    _streamOf = streamOf;
    _isRetaken = isRetaken;
    Slots = slots;
    // The small epsilon keeps a product such as 0.3 x 10 = 3.0000000000000004 from rounding up to a fourth slot.
    Reserved = slots == 1 ? 0 : (int)Math.Ceiling((minimumShare * slots) - 1e-9);
  }

  /// <summary>Rows that may run at once.</summary>
  public int Slots { get; }

  /// <summary>The slots each class is guaranteed while both have work, and that re-taken work never takes.</summary>
  public int Reserved { get; }

  /// <summary>Rows taken and not yet completed.</summary>
  public int Running => _running[FRESH] + _running[RETAKEN];

  /// <summary>Re-taken rows taken and not yet completed.</summary>
  public int RunningRetaken => _running[RETAKEN];

  /// <summary>Whether any row is queued and not yet taken.</summary>
  public bool HasQueued => _queued > 0;

  /// <summary>Queues a row behind its stream's earlier rows.</summary>
  public void Enqueue(T item) {
    var key = _streamOf(item);
    if (!_streams.TryGetValue(key, out var stream)) {
      stream = new StreamRows();
      _streams.Add(key, stream);
    }
    var arrival = _arrivals++;
    stream.Rows.Enqueue((item, arrival));
    _queued++;
    if (!stream.Running && stream.Rows.Count == 1) {
      _ready[_classOf(item)].Enqueue(stream, arrival);
    }
  }

  /// <summary>Takes the next row that may run now, if any; its stream runs nothing else until it is completed.</summary>
  /// <param name="item">The row taken; the default when none may run.</param>
  public bool TryTake(out T item) {
    var cls = _nextClass();
    if (cls == NONE) {
      item = default!;
      return false;
    }
    var stream = _ready[cls].Dequeue();
    (item, _) = stream.Rows.Dequeue();
    stream.Running = true;
    stream.RunningClass = cls;
    _running[cls]++;
    _queued--;
    return true;
  }

  /// <summary>Says no more rows will be queued: a consumer that finds nothing left queued may then stop.</summary>
  public void EndInput() => _inputEnded = true;

  /// <summary>
  /// What a consumer does next: take a row that may run now; or, when none may, stop if the input has ended and nothing is
  /// left queued, and otherwise wait. A row may be queued and still not runnable (its stream is running, or its class is
  /// at its cap); a consumer waits for it rather than stopping.
  /// </summary>
  /// <param name="item">The row to run when the step is <see cref="DispatchStep.Take"/>; the default otherwise.</param>
  public DispatchStep Next(out T item) {
    if (TryTake(out item)) {
      return DispatchStep.Take;
    }
    return _inputEnded && !HasQueued ? DispatchStep.Finished : DispatchStep.Wait;
  }

  /// <summary>Frees the slot a taken row held; its stream's next row, if any, waits its turn by its arrival.</summary>
  public void Complete(T item) {
    var key = _streamOf(item);
    var stream = _streams[key];
    stream.Running = false;
    _running[stream.RunningClass]--;
    if (stream.Rows.TryPeek(out var next)) {
      _ready[_classOf(next.Item)].Enqueue(stream, next.Arrival);
    } else {
      _ = _streams.Remove(key);
    }
  }

  private int _classOf(T item) => _isRetaken(item) ? RETAKEN : FRESH;

  private int _nextClass() {
    if (Running >= Slots) {
      return NONE;
    }
    long retakenArrival = 0;
    var fresh = _ready[FRESH].TryPeek(out _, out var freshArrival);
    var retaken = _running[RETAKEN] < Slots - Reserved && _ready[RETAKEN].TryPeek(out _, out retakenArrival);
    if (!fresh) {
      return retaken ? RETAKEN : NONE;
    }
    if (!retaken) {
      return FRESH;
    }
    // Both have work: a class below its minimum first, then arrival order.
    if (_running[RETAKEN] < Reserved) {
      return RETAKEN;
    }
    if (_running[FRESH] < Reserved) {
      return FRESH;
    }
    return retakenArrival < freshArrival ? RETAKEN : FRESH;
  }

  private sealed class StreamRows {
    public Queue<(T Item, long Arrival)> Rows { get; } = new();
    public bool Running { get; set; }
    public int RunningClass { get; set; }
  }
}

/// <summary>What a dispatch consumer does next (#3007).</summary>
internal enum DispatchStep {
  /// <summary>Run the row it was given.</summary>
  Take,
  /// <summary>Wait to be woken: a row may yet become runnable or arrive.</summary>
  Wait,
  /// <summary>Stop: the input has ended and nothing is left queued.</summary>
  Finished,
}
