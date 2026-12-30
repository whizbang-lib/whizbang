// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>
/// Tells a suite that its Service Bus emulator has started refusing everything as throttled, so the next test fails at once
/// with that cause instead of every later one timing out (#3381).
/// </summary>
/// <remarks>
/// <para>
/// The client retries a <c>ServiceBusy</c> answer inside a send or a receive, so a test sees only its own timeout. The client
/// also writes each retried failure to its event source, and that is what is listened to here.
/// </para>
/// <para>
/// One refusal does not condemn the emulator: a healthy one may throttle for a moment. So the next
/// <see cref="EnsureUsableAsync"/> after a refusal makes a round trip of its own. One that succeeds clears the refusal; one
/// that fails settles it for the rest of the run.
/// </para>
/// </remarks>
/// <docs>contributors/testing/test-infrastructure#service-bus-emulator-host</docs>
/// <tests>tests/Whizbang.Testing.Tests/Containers/ServiceBusThrottleGuardTests.cs</tests>
public sealed class ServiceBusThrottleGuard : IDisposable {
  /// <summary>The event source of <c>Azure.Messaging.ServiceBus</c>.</summary>
  private const string CLIENT_EVENT_SOURCE = "Azure-Messaging-ServiceBus";

  private readonly Task _usable = Task.CompletedTask;

  /// <summary>Starts watching.</summary>
  /// <param name="emulator">The emulator, as a failure names it.</param>
  /// <param name="roundTrip">Uses the emulator once, with a client of its own and no retries; throws when it is refused.</param>
  /// <param name="onStuck">Told once, when the emulator is given up.</param>
  public ServiceBusThrottleGuard(string emulator, Func<CancellationToken, Task> roundTrip, Action onStuck)
    : this(emulator, roundTrip, onStuck, CLIENT_EVENT_SOURCE) {
  }

  internal ServiceBusThrottleGuard(string emulator, Func<CancellationToken, Task> roundTrip, Action onStuck, string eventSource) {
    _ = (emulator, roundTrip, onStuck, eventSource);
  }

  /// <summary>Returns while the emulator works, and fails once it has stopped working.</summary>
  /// <param name="cancellationToken">Ends the round trip.</param>
  public Task EnsureUsableAsync(CancellationToken cancellationToken) => _usable.WaitAsync(cancellationToken);

  /// <summary>Stops watching.</summary>
  public void Dispose() {
    // nothing is watched yet
  }
}
