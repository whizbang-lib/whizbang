// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// The receive slots one subscription of this instance has in use, and until when it had no room to take another
/// message (#3462). A message that waits for a slot is waiting its turn, not stuck, so the receive-liveness watchdog does
/// not count that time.
/// </summary>
/// <remarks>
/// <para>
/// On a session subscription a slot is a session the processor holds, whether it is working or idle: the SDK raises the
/// initializing hook when it accepts one and the closing hook whenever it closes one, a lost lock included. Without
/// sessions a slot is a message whose handler is running. Slots are kept by key, so a session seen accepted twice is one.
/// </para>
/// <para>
/// A slot counts only until the longest a receiver can hold a message has passed since its last delivery. A slot held
/// longer has a handler that hangs, or a close that was never seen, and neither explains why a message waits. Counting it
/// would hide exactly the stall the watchdog is for.
/// </para>
/// </remarks>
/// <param name="slots">How many sessions, or messages, this instance takes at once.</param>
/// <param name="longestHold">The longest a slot counts as in use after its last delivery; <see cref="TimeSpan.MaxValue"/> for no limit.</param>
/// <param name="timeProvider">Time source, injected so tests control the clock.</param>
/// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ReceiveSlotTrackerTests.cs</tests>
internal sealed class ReceiveSlotTracker(int slots, TimeSpan longestHold, TimeProvider timeProvider) {
  private readonly Lock _sync = new();
  private readonly Dictionary<string, DateTimeOffset> _lastDelivery = new(StringComparer.Ordinal);
  private DateTimeOffset _fullUntil = DateTimeOffset.MinValue;

  /// <summary>How many sessions, or messages, this instance takes at once.</summary>
  public int Slots { get; } = slots;

  /// <summary>
  /// The last moment every slot was in use. In the future while they all are: when the first of them stops counting,
  /// unless it is delivered another message or released before.
  /// </summary>
  public DateTimeOffset FullUntil {
    get {
      lock (_sync) {
        return _fullUntil;
      }
    }
  }

  /// <summary>A slot was taken, or was delivered its next message.</summary>
  public void Hold(string key) {
    lock (_sync) {
      var now = timeProvider.GetUtcNow();
      _lastDelivery[key] = now;
      _measure(now);
    }
  }

  /// <summary>A slot was freed.</summary>
  public void Release(string key) {
    lock (_sync) {
      _lastDelivery.Remove(key);
      _measure(timeProvider.GetUtcNow());
    }
  }

  // Looks at the slots one by one only while all of them may be in use, so a delivery is cheap when there is room.
  private void _measure(DateTimeOffset now) {
    if (_lastDelivery.Count >= Slots) {
      var first = DateTimeOffset.MaxValue;
      foreach (var (key, lastDelivery) in _lastDelivery) {
        if (now - lastDelivery >= longestHold) {
          _lastDelivery.Remove(key);
        } else if (lastDelivery < first) {
          first = lastDelivery;
        }
      }
      if (_lastDelivery.Count >= Slots) {
        _fullUntil = longestHold < DateTimeOffset.MaxValue - first ? first + longestHold : DateTimeOffset.MaxValue;
        return;
      }
    }
    if (_fullUntil > now) {
      _fullUntil = now;
    }
  }
}
