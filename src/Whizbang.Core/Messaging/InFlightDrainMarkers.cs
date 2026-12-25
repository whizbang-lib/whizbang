// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The streams a drain channel's workers are draining now, each marked when its drain starts (or refreshes) and cleared
/// when it ends, with a marker no drain has refreshed for the channel's maximum age treated as lapsed.
/// </summary>
/// <remarks>
/// <para>
/// The claim passes these streams to <c>claim_work</c>, which does not re-offer them (#3194), so a marker stranded by a
/// drain that hung, crashed before clearing it or was canceled keeps its stream out of the re-offer until it lapses. The
/// age bounds that stall; it is <c>Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds</c> (#3218).
/// </para>
/// <para>
/// Lapsed markers are evicted on every read and every mark, never on a timer: those are the only moments the set is
/// consulted or grows. Shared by the outbox, inbox and perspective drain channels.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InFlightDrainMarkersTests.cs</tests>
internal sealed class InFlightDrainMarkers {
  /// <summary>The maximum age a channel built without one uses: <see cref="Workers.ClaimWorkerOptions.InFlightDrainMaxAgeSeconds"/>'s default.</summary>
  internal static readonly TimeSpan DefaultMaxAge =
    TimeSpan.FromSeconds(Workers.ClaimWorkerOptions.DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS);

  private readonly ConcurrentDictionary<Guid, long> _markers = new();
  private readonly TimeProvider _time;
  private readonly TimeSpan _maxAge;
  private readonly Action<Guid>? _evicted;

  /// <summary>Creates an empty set.</summary>
  /// <param name="timeProvider">The clock markers are stamped and aged on; the system clock when null.</param>
  /// <param name="maxAge">How long a marker no drain refreshes stays in force; <see cref="DefaultMaxAge"/> when not positive.</param>
  /// <param name="evicted">Called with a stream whose marker lapsed and was evicted, never for one cleared by its drain.</param>
  internal InFlightDrainMarkers(TimeProvider? timeProvider, TimeSpan maxAge, Action<Guid>? evicted = null) {
    _time = timeProvider ?? TimeProvider.System;
    _maxAge = maxAge > TimeSpan.Zero ? maxAge : DefaultMaxAge;
    _evicted = evicted;
  }

  /// <summary>Whether <paramref name="streamId"/> is marked and its marker has not lapsed.</summary>
  internal bool Contains(Guid streamId) {
    EvictLapsed();
    return _markers.ContainsKey(streamId);
  }

  /// <summary>Marks <paramref name="streamId"/> as draining now, or refreshes its marker.</summary>
  internal void Mark(Guid streamId) {
    EvictLapsed();
    _markers[streamId] = _time.GetUtcNow().UtcTicks;
  }

  /// <summary>
  /// Raised when a stream stops being in flight: its drain cleared its marker, or the marker lapsed (#3314). A claim that
  /// passed the stream over for a doorbell is owed a claim from here, since nothing else announces that the stream can be
  /// offered again.
  /// </summary>
  internal event Action<Guid>? Ended;

  /// <summary>Clears the marker of <paramref name="streamId"/>, whose drain ended, and reports the end when it held one.</summary>
  internal void Clear(Guid streamId) {
    if (_markers.TryRemove(streamId, out _)) {
      Ended?.Invoke(streamId);
    }
  }

  /// <summary>The streams marked now, lapsed markers evicted first.</summary>
  internal IEnumerable<Guid> Streams {
    get {
      EvictLapsed();
      return _markers.Keys;
    }
  }

  /// <summary>Evicts every marker older than the maximum age.</summary>
  internal void EvictLapsed() {
    var cutoffTicks = (_time.GetUtcNow() - _maxAge).UtcTicks;
    foreach (var entry in _markers) {
      if (entry.Value <= cutoffTicks) {
        _ = RemoveIfUnchanged(entry);
      }
    }
  }

  /// <summary>
  /// Evicts the marker <paramref name="observed"/> was read from, unless a drain refreshed it after the read.
  /// </summary>
  /// <remarks>
  /// Removed by key and value (#3218). An eviction reads a marker, finds it lapsed and removes it; a drain that refreshed
  /// the marker between the read and the removal is still running, and removing by key alone threw its fresh marker
  /// away, so its stream was offered again while it drained.
  /// </remarks>
  /// <returns>Whether the marker was evicted.</returns>
  internal bool RemoveIfUnchanged(KeyValuePair<Guid, long> observed) {
    if (!_markers.TryRemove(observed)) {
      return false;
    }
    _evicted?.Invoke(observed.Key);
    Ended?.Invoke(observed.Key);
    return true;
  }
}
