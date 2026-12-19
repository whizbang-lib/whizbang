// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Channel surface carrying drain-mode stream IDs from <c>ClaimWorker</c> to
/// <c>PerspectiveWorker</c>. Drain mode is the SQL-detected case where a stream has many leased
/// perspective events ready for batch processing — <c>claim_work</c> returns the stream ID
/// (rather than per-event work items) so the worker can do a single batched fetch + run.
/// </summary>
/// <remarks>
/// Separate from <see cref="IPerspectiveChannelWriter"/> because the payload is a bare stream
/// <see cref="Guid"/>, not a <see cref="PerspectiveWork"/> item. Singleton so producer and
/// consumer share the same underlying channel.
/// </remarks>
/// <docs>operations/workers/perspective-worker</docs>
public interface IPerspectiveDrainChannel {
  /// <summary>Reader for the worker.</summary>
  ChannelReader<Guid> Reader { get; }

  /// <summary>Writes a drain-mode stream ID for the worker to pick up.</summary>
  ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>Synchronous best-effort write; returns false when the channel is closed.</summary>
  bool TryWrite(Guid streamId);

  /// <summary>
  /// Returns true if the given stream_id is currently being drained by a worker.
  /// Defense-in-depth for <see cref="ClaimWorker"/>: avoids re-queuing stream_ids whose drain
  /// is already in flight — symmetric with <see cref="IOutboxDrainChannel"/> Part B.
  /// </summary>
  bool IsInFlight(Guid streamId) => false;

  /// <summary>Marks a stream_id as currently being drained. Called by <c>PerspectiveWorker</c>
  /// before processing the stream; cleared via <see cref="MarkDrained"/> after the drain session.</summary>
  void MarkDraining(Guid streamId) { }

  /// <summary>Clears the in-flight marker. Called by <c>PerspectiveWorker</c> when the drain session ends.</summary>
  void MarkDrained(Guid streamId) { }

  /// <summary>The streams being drained now (#2557): a partition is handed over only once none of its streams is.</summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
  IEnumerable<Guid> InFlightStreams => [];

  /// <summary>Records the perspective name currently draining on <paramref name="streamId"/> for diagnostics (#3194).</summary>
  void SetActivePerspective(Guid streamId, string perspectiveName) { }

  /// <summary>Clears any recorded active perspective name on <paramref name="streamId"/> (#3194).</summary>
  void ClearActivePerspective(Guid streamId) { }

  /// <summary>Returns the recorded active perspective name on <paramref name="streamId"/>, if any (#3194).</summary>
  string? GetActivePerspective(Guid streamId) => null;
}

/// <summary>Default unbounded channel implementation.</summary>
/// <docs>operations/workers/perspective-worker#the-perspective-work-pipeline</docs>
public sealed class PerspectiveDrainChannel : IPerspectiveDrainChannel {
  private static readonly TimeSpan _defaultInFlightMaxAge = TimeSpan.FromSeconds(600);
  private readonly Channel<Guid> _channel;
  private readonly ConcurrentDictionary<Guid, long> _inFlight = new();
  private readonly ConcurrentDictionary<Guid, string> _activePerspectives = new();
  private readonly TimeProvider _timeProvider;
  private readonly TimeSpan _inFlightMaxAge;

  /// <summary>Creates an unbounded channel — drain stream IDs are small and infrequent.</summary>
  public PerspectiveDrainChannel() : this(null, _defaultInFlightMaxAge) { }

  /// <summary>Creates an unbounded channel with a custom clock.</summary>
  public PerspectiveDrainChannel(TimeProvider? timeProvider) : this(timeProvider, _defaultInFlightMaxAge) { }

  /// <summary>Creates an unbounded channel with a custom clock and in-flight marker expiration.</summary>
  public PerspectiveDrainChannel(TimeProvider? timeProvider, TimeSpan inFlightMaxAge) {
    _timeProvider = timeProvider ?? TimeProvider.System;
    _inFlightMaxAge = inFlightMaxAge > TimeSpan.Zero ? inFlightMaxAge : _defaultInFlightMaxAge;
    _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions {
      SingleReader = false,
      SingleWriter = false,
      AllowSynchronousContinuations = false,
    });
  }

  /// <inheritdoc />
  public ChannelReader<Guid> Reader => _channel.Reader;

  /// <inheritdoc />
  public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default)
    => _channel.Writer.WriteAsync(streamId, cancellationToken);

  /// <inheritdoc />
  public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);

  /// <inheritdoc />
  public bool IsInFlight(Guid streamId) {
    _evictLapsed();
    return _inFlight.ContainsKey(streamId);
  }

  /// <inheritdoc />
  public void MarkDraining(Guid streamId) {
    _evictLapsed();
    _inFlight[streamId] = _timeProvider.GetUtcNow().UtcTicks;
  }

  /// <inheritdoc />
  public void MarkDrained(Guid streamId) {
    _inFlight.TryRemove(streamId, out _);
    _activePerspectives.TryRemove(streamId, out _);
  }

  /// <inheritdoc />
  public void SetActivePerspective(Guid streamId, string perspectiveName) {
    if (!string.IsNullOrEmpty(perspectiveName)) {
      _activePerspectives[streamId] = perspectiveName;
    }
  }

  /// <inheritdoc />
  public void ClearActivePerspective(Guid streamId) => _activePerspectives.TryRemove(streamId, out _);

  /// <inheritdoc />
  public string? GetActivePerspective(Guid streamId) =>
    _activePerspectives.TryGetValue(streamId, out var name) ? name : null;

  /// <inheritdoc />
  public IEnumerable<Guid> InFlightStreams {
    get {
      _evictLapsed();
      return _inFlight.Keys;
    }
  }

  private void _evictLapsed() {
    var cutoffTicks = (_timeProvider.GetUtcNow() - _inFlightMaxAge).UtcTicks;
    foreach (var entry in _inFlight) {
      if (entry.Value <= cutoffTicks) {
        _inFlight.TryRemove(entry.Key, out _);
        _activePerspectives.TryRemove(entry.Key, out _);
      }
    }
  }
}
