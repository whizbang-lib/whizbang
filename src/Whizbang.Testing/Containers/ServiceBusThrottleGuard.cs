// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Tracing;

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

  private readonly string _emulator;
  private readonly Func<CancellationToken, Task> _roundTrip;
  private readonly Action _onStuck;
  private readonly RefusalListener _refusals;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private InvalidOperationException? _stuck;

  /// <summary>Starts watching.</summary>
  /// <param name="emulator">The emulator, as a failure names it.</param>
  /// <param name="roundTrip">Uses the emulator once, with a client of its own and no retries; throws when it is refused.</param>
  /// <param name="onStuck">Told once, when the emulator is given up.</param>
  public ServiceBusThrottleGuard(string emulator, Func<CancellationToken, Task> roundTrip, Action onStuck)
    : this(emulator, roundTrip, onStuck, CLIENT_EVENT_SOURCE) {
  }

  internal ServiceBusThrottleGuard(string emulator, Func<CancellationToken, Task> roundTrip, Action onStuck, string eventSource) {
    _emulator = emulator;
    _roundTrip = roundTrip;
    _onStuck = onStuck;
    _refusals = new(eventSource);
  }

  /// <summary>Returns while the emulator works, and fails once it has stopped working. It costs nothing until the client
  /// has reported a refusal.</summary>
  /// <param name="cancellationToken">Ends the round trip.</param>
  /// <exception cref="InvalidOperationException">The emulator refuses everything; this and every later test cannot pass.</exception>
  /// <tests>tests/Whizbang.Testing.Tests/Containers/ServiceBusThrottleGuardTests.cs:ARefusalThatLasts_FailsThisTestAndEveryLaterOneAsync</tests>
  public async Task EnsureUsableAsync(CancellationToken cancellationToken) {
    if (_refusals.First is not { } refusal) {
      return;
    }
    await _gate.WaitAsync(cancellationToken);
    try {
      if (_stuck is null) {
        await _roundTrip(cancellationToken);
        _refusals.Forget(refusal);
        return;
      }
    } catch (Exception failure) when (!cancellationToken.IsCancellationRequested) {
      _stuck = new($"The Service Bus emulator '{_emulator}' began to refuse requests at {refusal.At:HH:mm:ss} UTC and still does, so "
        + "this test and every later one fails at once instead of timing out. It is not known to recover from this, and is "
        + $"removed when this run ends. Its first refusal: {refusal.Answer}", failure);
      _onStuck();
    } finally {
      _ = _gate.Release();
    }
    throw new InvalidOperationException(_stuck.Message, _stuck.InnerException);
  }

  /// <summary>The refusal among an event's values; null when it carries none, or no values at all.</summary>
  internal static string? RefusalIn(IEnumerable<object?>? payload) =>
    payload?.OfType<string>().FirstOrDefault(report => report.Contains("ServiceBusy", StringComparison.Ordinal));

  /// <summary>Stops watching.</summary>
  public void Dispose() {
    _refusals.Dispose();
    _gate.Dispose();
  }

  /// <summary>The first refusal the client reported: when, and the first line of what it reported.</summary>
  private sealed record Refusal(DateTimeOffset At, string Answer);

  /// <summary>
  /// Keeps the first refusal the client writes to its event source. The source's name is a primary constructor parameter, so
  /// it is set before the base constructor runs, which already calls <see cref="OnEventSourceCreated"/> for every source.
  /// </summary>
  private sealed class RefusalListener(string eventSource) : EventListener {
    private readonly string _eventSource = eventSource;
    private Refusal? _first;

    internal Refusal? First => Volatile.Read(ref _first);

    /// <summary>Forgets <paramref name="refusal"/>, so the next one is reported as new.</summary>
    internal void Forget(Refusal refusal) => _ = Interlocked.CompareExchange(ref _first, null, refusal);

    protected override void OnEventSourceCreated(EventSource eventSource) {
      if (eventSource.Name == _eventSource) {
        EnableEvents(eventSource, EventLevel.Warning);
      }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData) {
      if (RefusalIn(eventData.Payload) is not { } report) {
        return;
      }
      var refusal = new Refusal(new DateTimeOffset(eventData.TimeStamp, TimeSpan.Zero), report.Split('\n')[0].Trim());
      if (Interlocked.CompareExchange(ref _first, refusal, null) is null) {
        // The test that met it still ends on its own timeout; this line says why.
        Console.WriteLine($"[ServiceBusEmulator] The emulator refused a request at {refusal.At:HH:mm:ss} UTC: {refusal.Answer}");
      }
    }
  }
}
