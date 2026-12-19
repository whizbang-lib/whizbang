// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3218: the drain channels' in-flight markers. A marker no drain refreshes lapses after the maximum age, and an eviction
/// removes only the marker it read as lapsed: one a drain refreshed in the meantime stays, so the stream stays out of
/// the claim's re-offer while its drain runs.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/InFlightDrainMarkers.cs</code-under-test>
public class InFlightDrainMarkersTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task AMarkerRefreshedAfterItWasReadAsLapsed_IsNotEvictedAsync() {
    var clock = new FakeTimeProvider(_start);
    var evicted = new List<Guid>();
    var markers = new InFlightDrainMarkers(clock, TimeSpan.FromSeconds(60), evicted.Add);
    var stream = TrackedGuid.New().Value;
    markers.Mark(stream);
    // What an eviction reads of the marker before it removes it: the stamp of the first mark, by then lapsed.
    var observed = new KeyValuePair<Guid, long>(stream, _start.UtcTicks);

    clock.Advance(TimeSpan.FromSeconds(61));
    // The drain refreshes the marker between the eviction's read and its removal.
    markers.Mark(stream);
    var removed = markers.RemoveIfUnchanged(observed);

    await Assert.That(removed).IsFalse()
      .Because("the marker the eviction read is gone; the one in force was refreshed after the read");
    await Assert.That(markers.Contains(stream)).IsTrue()
      .Because("a drain that refreshed its marker is still running, so its stream must stay out of the re-offer");
    await Assert.That(evicted).IsEmpty();
  }

  [Test]
  public async Task AMarkerStillAsRead_IsEvicted_AndReportedAsync() {
    var clock = new FakeTimeProvider(_start);
    var evicted = new List<Guid>();
    var markers = new InFlightDrainMarkers(clock, TimeSpan.FromSeconds(60), evicted.Add);
    var stream = TrackedGuid.New().Value;
    markers.Mark(stream);

    clock.Advance(TimeSpan.FromSeconds(61));
    var removed = markers.RemoveIfUnchanged(new KeyValuePair<Guid, long>(stream, _start.UtcTicks));

    await Assert.That(removed).IsTrue();
    await Assert.That(markers.Contains(stream)).IsFalse();
    await Assert.That(evicted).IsEquivalentTo(new[] { stream });
  }

  [Test]
  public async Task AMarkerAlreadyCleared_IsNotEvictedAgain_NorReportedAsync() {
    var clock = new FakeTimeProvider(_start);
    var evicted = new List<Guid>();
    var markers = new InFlightDrainMarkers(clock, TimeSpan.FromSeconds(60), evicted.Add);
    var stream = TrackedGuid.New().Value;
    markers.Mark(stream);
    markers.Clear(stream);

    var removed = markers.RemoveIfUnchanged(new KeyValuePair<Guid, long>(stream, _start.UtcTicks));

    await Assert.That(removed).IsFalse();
    await Assert.That(evicted).IsEmpty()
      .Because("a marker its drain cleared did not lapse");
  }

  [Test]
  public async Task AMarkerLapses_AtItsMaximumAge_AndNotBeforeAsync() {
    var clock = new FakeTimeProvider(_start);
    var markers = new InFlightDrainMarkers(clock, TimeSpan.FromSeconds(60));
    var stream = TrackedGuid.New().Value;
    markers.Mark(stream);

    clock.Advance(TimeSpan.FromSeconds(59));
    await Assert.That(markers.Streams).Contains(stream);

    clock.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(markers.Streams).DoesNotContain(stream);
  }

  [Test]
  public async Task WithoutAClock_MarkersAgeOnTheSystemClockAsync() {
    var markers = new InFlightDrainMarkers(null, TimeSpan.FromHours(1));
    var stream = TrackedGuid.New().Value;

    markers.Mark(stream);

    await Assert.That(markers.Contains(stream)).IsTrue();
  }
}
