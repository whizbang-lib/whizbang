// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Tracing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// #3381: an emulator that starts refusing everything during a run is named at the next test, instead of every later test
/// timing out. The refusals come from an event source of the test's own, written as the Service Bus client writes its retries.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/ServiceBusThrottleGuard.cs</code-under-test>
[NotInParallel(nameof(ServiceBusThrottleGuardTests))]
public sealed class ServiceBusThrottleGuardTests {
  private const string BUSY = "Azure.Messaging.ServiceBus.ServiceBusException: The request was terminated because the namespace "
    + "sbemulatorns is being throttled. Error code : 50002 (ServiceBusy).\n   at Somewhere";

  private int _roundTrips;
  private int _givenUp;

  [Test]
  public async Task WhileNothingIsRefused_TheEmulatorIsNotAskedAsync() {
    using var guard = _guard(refused: true);

    ClientEvents.Log.Retrying("Azure.Messaging.ServiceBus.ServiceBusException: it timed out (ServiceTimeout).");
    ClientEvents.Log.Counted(3);
    ClientEvents.Log.Empty();
    ClientEvents.Log.Detail(BUSY);
    await guard.EnsureUsableAsync(CancellationToken.None);

    await Assert.That(_roundTrips).IsEqualTo(0);
  }

  [Test]
  public async Task ARefusalThatLasts_FailsThisTestAndEveryLaterOneAsync() {
    using var guard = _guard(refused: true);
    ClientEvents.Log.Retrying(BUSY);
    ClientEvents.Log.Retrying(BUSY);

    var first = await Assert.That(async () => await guard.EnsureUsableAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    var second = await Assert.That(async () => await guard.EnsureUsableAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(first!.Message).Contains("'transport-0'").And.Contains("is being throttled").And.DoesNotContain("Somewhere");
    await Assert.That(first.InnerException!.Message).IsEqualTo("still refused");
    await Assert.That(second!.Message).IsEqualTo(first.Message);
    await Assert.That(_roundTrips).IsEqualTo(1).Because("what is settled is not asked again, so a later test fails at once");
    await Assert.That(_givenUp).IsEqualTo(1);
  }

  /// <summary>A healthy emulator may throttle for a moment; that fails no test.</summary>
  [Test]
  public async Task ARefusalThatPassed_IsForgotten_AndANewOneIsAskedAboutAgainAsync() {
    using var guard = _guard(refused: false);
    ClientEvents.Log.Retrying(BUSY);

    await guard.EnsureUsableAsync(CancellationToken.None);
    await guard.EnsureUsableAsync(CancellationToken.None);
    await Assert.That(_roundTrips).IsEqualTo(1);

    ClientEvents.Log.Retrying(BUSY);
    await guard.EnsureUsableAsync(CancellationToken.None);

    await Assert.That(_roundTrips).IsEqualTo(2);
    await Assert.That(_givenUp).IsEqualTo(0);
  }

  [Test]
  public async Task ACanceledCheck_SettlesNothingAsync() {
    using var canceled = new CancellationTokenSource();
    using var guard = new ServiceBusThrottleGuard("transport-0", async token => {
      _roundTrips++;
      if (_roundTrips == 1) {
        await canceled.CancelAsync();
      }
      token.ThrowIfCancellationRequested();
    }, () => _givenUp++, ClientEvents.NAME);
    ClientEvents.Log.Retrying(BUSY);

    await Assert.That(async () => await guard.EnsureUsableAsync(canceled.Token)).Throws<OperationCanceledException>();
    await guard.EnsureUsableAsync(CancellationToken.None);

    await Assert.That(_givenUp).IsEqualTo(0);
  }

  [Test]
  public async Task ARefusal_IsFoundAmongAnEventsValues_WhichMayBeMissingAsync() {
    await Assert.That(ServiceBusThrottleGuard.RefusalIn(null)).IsNull();
    await Assert.That(ServiceBusThrottleGuard.RefusalIn([3, null, "a timeout"])).IsNull();
    await Assert.That(ServiceBusThrottleGuard.RefusalIn([3, BUSY])).IsEqualTo(BUSY);
  }

  /// <summary>The public constructor listens to the Service Bus client's source, not to this test's.</summary>
  [Test]
  public async Task ByDefault_ItListensToTheServiceBusClientAsync() {
    using var guard = new ServiceBusThrottleGuard("transport-0", _ => Task.FromException(new InvalidOperationException()), () => _givenUp++);
    using var client = new EventSource("Azure-Messaging-ServiceBus");

    ClientEvents.Log.Retrying(BUSY);
    await guard.EnsureUsableAsync(CancellationToken.None);
    client.Write("Retrying", new EventSourceOptions { Level = EventLevel.Warning }, new { exception = BUSY });

    await Assert.That(async () => await guard.EnsureUsableAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    await Assert.That(_givenUp).IsEqualTo(1);
  }

  private ServiceBusThrottleGuard _guard(bool refused) => new("transport-0", _ => {
    _roundTrips++;
    return refused ? Task.FromException(new InvalidOperationException("still refused")) : Task.CompletedTask;
  }, () => _givenUp++, ClientEvents.NAME);

  /// <summary>Writes what the Service Bus client writes: a warning with the exception's text for each retry.</summary>
  [EventSource(Name = NAME)]
  private sealed class ClientEvents : EventSource {
    internal const string NAME = "Whizbang-Testing-ServiceBusThrottleGuard";

    internal static readonly ClientEvents Log = new();

    [Event(1, Level = EventLevel.Warning)]
    public void Retrying(string exception) => WriteEvent(1, exception);

    [Event(2, Level = EventLevel.Warning)]
    public void Counted(int count) => WriteEvent(2, count);

    [Event(3, Level = EventLevel.Verbose)]
    public void Detail(string exception) => WriteEvent(3, exception);

    [Event(4, Level = EventLevel.Warning)]
    public void Empty() => WriteEvent(4);
  }
}
