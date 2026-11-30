// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable RCS1163, S2325, IDE0060, CA1822 // RED stub (#2659): the implementation replaces it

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
internal sealed class StreamReads {
  private static readonly AsyncLocal<StreamReads?> _current = new();
  private readonly Lock _gate = new();

  /// <summary>The reads of the open handling, or null outside one.</summary>
  internal static StreamReads? Current => _current.Value;

  /// <summary>Opens the reads of a handling, or joins the open one, until the returned scope is disposed.</summary>
  internal static Scope Begin() => throw new NotImplementedException();

  /// <summary>
  /// Records that the open work read <paramref name="streamId"/> at <paramref name="version"/>: the work's first event on
  /// the stream, held already or emitted later, names it.
  /// </summary>
  internal void Observe(Guid streamId, long version) {
    lock (_gate) {
      throw new NotImplementedException();
    }
  }

  /// <summary><paramref name="message"/>, naming the version its stream was read at when it is the work's first event on it.</summary>
  internal OutboxMessage Stamp(OutboxMessage message) {
    lock (_gate) {
      throw new NotImplementedException();
    }
  }

  /// <summary>Ends the reads <see cref="Begin"/> opened; a scope that joined an open one leaves it open.</summary>
  internal readonly struct Scope : IDisposable {
    /// <inheritdoc />
    public void Dispose() => throw new NotImplementedException();
  }
}
