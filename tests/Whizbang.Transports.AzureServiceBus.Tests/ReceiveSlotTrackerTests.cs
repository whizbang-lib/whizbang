// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Unit tests for <see cref="ReceiveSlotTracker"/>: until when an instance had no room to take another message (#3462).
/// </summary>
public class ReceiveSlotTrackerTests {
  private static readonly TimeSpan _longestHold = TimeSpan.FromMinutes(10);
  private readonly FakeTimeProvider _time = new();

  private ReceiveSlotTracker _tracker(int slots, TimeSpan? longestHold = null) => new(slots, longestHold ?? _longestHold, _time);

  [Test]
  public async Task FullUntil_WithASlotFree_IsNeverAsync() {
    var tracker = _tracker(2);
    tracker.Hold("a");

    await Assert.That(tracker.FullUntil).IsEqualTo(DateTimeOffset.MinValue);
    await Assert.That(tracker.Slots).IsEqualTo(2);
  }

  /// <summary>While every slot is held the instance is full until the first of them could no longer hold its message.</summary>
  [Test]
  public async Task FullUntil_EverySlotHeld_IsWhenTheFirstHoldRunsOutAsync() {
    var tracker = _tracker(2);
    tracker.Hold("a");
    var first = _time.GetUtcNow();
    _time.Advance(TimeSpan.FromMinutes(1));
    tracker.Hold("b");

    await Assert.That(tracker.FullUntil).IsEqualTo(first + _longestHold);
  }

  /// <summary>A delivery on a held slot shows its handler is working, so its hold starts again.</summary>
  [Test]
  public async Task FullUntil_AnotherDeliveryOnAHeldSlot_MovesOnAsync() {
    var tracker = _tracker(1);
    tracker.Hold("a");
    _time.Advance(TimeSpan.FromMinutes(9));
    tracker.Hold("a");

    await Assert.That(tracker.FullUntil).IsEqualTo(_time.GetUtcNow() + _longestHold);
  }

  [Test]
  public async Task FullUntil_ASlotIsReleased_IsThatMomentAsync() {
    var tracker = _tracker(2);
    tracker.Hold("a");
    tracker.Hold("b");
    _time.Advance(TimeSpan.FromMinutes(3));
    var freed = _time.GetUtcNow();
    tracker.Release("a");
    _time.Advance(TimeSpan.FromMinutes(3));
    tracker.Release("b");
    tracker.Release("never held");

    await Assert.That(tracker.FullUntil).IsEqualTo(freed)
      .Because("only the release that made room moves it");
  }

  /// <summary>One session accepted twice, its first close never seen, is one slot: nothing drifts toward a false full.</summary>
  [Test]
  public async Task Hold_TheSameSlotTwice_CountsOnceAsync() {
    var tracker = _tracker(2);
    tracker.Hold("a");
    tracker.Hold("a");

    await Assert.That(tracker.FullUntil).IsEqualTo(DateTimeOffset.MinValue);
  }

  /// <summary>A slot held past the longest hold is hung or lost, and explains nothing: it no longer counts as in use.</summary>
  [Test]
  public async Task Hold_AfterAnotherSlotOutlivedItsHold_IsNotFullAsync() {
    var tracker = _tracker(2);
    tracker.Hold("hung");
    _time.Advance(_longestHold);
    tracker.Hold("b");

    await Assert.That(tracker.FullUntil).IsEqualTo(DateTimeOffset.MinValue);
  }

  /// <summary>With no longest hold, a held slot counts until it is released.</summary>
  [Test]
  public async Task FullUntil_UnlimitedHold_HasNoEndUntilReleasedAsync() {
    var tracker = _tracker(1, TimeSpan.MaxValue);
    tracker.Hold("a");
    await Assert.That(tracker.FullUntil).IsEqualTo(DateTimeOffset.MaxValue);

    tracker.Release("a");
    await Assert.That(tracker.FullUntil).IsEqualTo(_time.GetUtcNow());
  }
}
