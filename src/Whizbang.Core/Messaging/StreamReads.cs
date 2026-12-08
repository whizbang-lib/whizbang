// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The stream versions the open handling read (#2659): a receptor body and the cascade of what it returns are one unit of
/// work, and the unit's first event on a stream it read names the version it read, so the store appends the unit only if
/// the stream has not moved since.
/// </summary>
/// <remarks>
/// <para>
/// Opened around every receptor body that holds its writes and around the cascade of what it returns, so the one read a
/// body makes reaches an event it publishes before or after the read and the event it returns. A scope opened inside an
/// open one joins it: a receptor invoked locally from inside another is part of the same open work.
/// </para>
/// <para>
/// The first version recorded for a stream wins: it is the one the work decided on. Once an event names it, the stream is
/// checked, and the work's later events on it follow that event.
/// </para>
/// </remarks>
/// <docs>fundamentals/event-store/optimistic-concurrency#how-the-version-travels</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamReadsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/StreamReadsComponentTests.cs</tests>
internal sealed class StreamReads {
  private static readonly AsyncLocal<StreamReads?> _current = new();
  private readonly Lock _gate = new();

  /// <summary>The streams read whose version no event of the work names yet, with the version read.</summary>
  private Dictionary<Guid, long>? _read;

  /// <summary>The streams whose first event in the work names a version: the work's later events follow it.</summary>
  private HashSet<Guid>? _checked;

  /// <summary>Whether the handling these reads belong to has ended (#2944).</summary>
  private volatile bool _ended;

  /// <summary>
  /// The reads of the open handling, or null outside one. Work a receptor started that outlives it still carries the
  /// handling's reads once the handling ended (#2944); they are no longer open, so that work sees none, and an event it
  /// writes later names no version the handling read.
  /// </summary>
  internal static StreamReads? Current => _current.Value is { _ended: false } open ? open : null;

  /// <summary>
  /// Opens the reads of a handling, or joins the open one, until the returned scope is disposed. Reads that ended are
  /// never joined: a handling in work that outlived the one that read opens its own.
  /// </summary>
  internal static Scope Begin() {
    if (Current is not null) {
      return default;
    }
    var opened = new StreamReads();
    _current.Value = opened;
    return new Scope(opened);
  }

  /// <summary><paramref name="message"/> as the open handling's reads stamp it, or as it is outside a handling.</summary>
  internal static OutboxMessage Stamped(OutboxMessage message) => Current?.Stamp(message) ?? message;

  /// <summary>
  /// Starts detached work, on the flow it runs on, with no reads (#2944): a detached stage outlives the handling that
  /// starts it and never joins its reads. Called by <see cref="DispatchOutboxCollector.ClearForDetachedWork"/>.
  /// </summary>
  internal static void ClearForDetachedWork() => _current.Value = null;

  /// <summary>
  /// Records that the open work read <paramref name="streamId"/> at <paramref name="version"/>: the work's first event on
  /// the stream, held already or emitted later, names it.
  /// </summary>
  internal void Observe(Guid streamId, long version) {
    lock (_gate) {
      if (_checked?.Contains(streamId) == true || _read?.ContainsKey(streamId) == true) {
        return;
      }
      // A receptor that published before it read: the event it holds is the work's first on the stream.
      if (DispatchOutboxCollector.Current?.TryNameVersionOnFirstHeldEvent(streamId, version) == true) {
        (_checked ??= []).Add(streamId);
        return;
      }
      (_read ??= [])[streamId] = version;
    }
  }

  /// <summary><paramref name="message"/>, naming the version its stream was read at when it is the work's first event on it.</summary>
  internal OutboxMessage Stamp(OutboxMessage message) {
    if (!message.IsEvent || message.StreamId is not { } streamId) {
      return message;
    }
    lock (_gate) {
      if (_checked?.Contains(streamId) == true) {
        return message;
      }
      if (message.ExpectedStreamVersion is not null) {
        // Already named (a nested handling's event, handed back): it checks the stream for the whole work.
        _read?.Remove(streamId);
        (_checked ??= []).Add(streamId);
        return message;
      }
      if (_read is null || !_read.Remove(streamId, out var version)) {
        return message;
      }
      (_checked ??= []).Add(streamId);
      return message with { ExpectedStreamVersion = version };
    }
  }

  /// <summary>Ends the reads <see cref="Begin"/> opened; a scope that joined an open one leaves it open.</summary>
  internal readonly struct Scope : IDisposable {
    private readonly StreamReads? _opened;

    internal Scope(StreamReads opened) {
      _opened = opened;
    }

    /// <inheritdoc />
    public void Dispose() {
      if (_opened is not null) {
        _opened._ended = true;
        _current.Value = null;
      }
    }
  }
}
