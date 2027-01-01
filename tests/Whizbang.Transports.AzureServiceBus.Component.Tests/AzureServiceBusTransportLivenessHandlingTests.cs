// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// The transport's <see cref="ReceiveLivenessWatchdog"/> while a handler is still running (#3462): each test holds a
/// delivery open and waits for the signal that its handler was reached, so these are component tests. The wiring that
/// runs in one flow is in <c>AzureServiceBusTransportLivenessWiringTests</c>.
/// </summary>
/// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
[Timeout(60_000)]
public class AzureServiceBusTransportLivenessHandlingTests {
  private static readonly JsonSerializerOptions _combinedOptions = JsonContextRegistry.CreateCombinedOptions();
  private static readonly TimeSpan _threshold = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan _pastThreshold = TimeSpan.FromMinutes(6);
  private static readonly TimeSpan _confirmation = TimeSpan.FromMinutes(10);

  /// <summary>
  /// A subscription recovered while it is receiving is reported for replacement once, and nothing is settled on the
  /// message it is handling: the handler finishes and completes it.
  /// </summary>
  [Test]
  public async Task StalledSubscription_StillHandlingAnotherMessage_IsReportedOnceAndTheMessageCompletesAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => { handling.TrySetResult(); return release.Task; }, _destination(), new TransportBatchOptions());
    var reported = 0;
    subscription.OnDisconnected += (_, _) => reported++;
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();
    time.Advance(_confirmation);
    var receiver = new RecordingTransportSessionReceiver();
    var delivery = client.LastSessionProcessor!.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), sequenceNumber: 2), receiver));
    await handling.Task;

    await transport.LivenessWatchdog.ProbeAsync();
    await transport.LivenessWatchdog.ProbeAsync();
    release.SetResult();
    await delivery;

    await Assert.That(reported).IsEqualTo(1);
    await Assert.That(recoveryCalls).IsEmpty();
    await Assert.That(receiver.Completed).Count().IsEqualTo(1);
    await Assert.That(receiver.Abandoned).IsEmpty();
    await Assert.That(receiver.DeadLettered).IsEmpty();
  }

  /// <summary>Without sessions, a slot is a message whose handler is running.</summary>
  [Test]
  public async Task NonSessionSubscription_EveryCallInProgress_CountsTheStallFromTheCallThatEndsAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: false, slots: 1);
    var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await transport.SubscribeAsync((_, _, _) => { handling.TrySetResult(); return release.Task; }, _destination());
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();
    var delivery = client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), sequenceNumber: 2),
      new RecordingTransportReceiver()));
    await handling.Task;

    time.Advance(TimeSpan.FromMinutes(9));
    release.SetResult();
    await delivery;
    time.Advance(TimeSpan.FromMinutes(9));
    await transport.LivenessWatchdog.ProbeAsync();
    await Assert.That(recoveryCalls).IsEmpty()
      .Because("the only call ended nine minutes ago, so there has been room for nine minutes");

    time.Advance(TimeSpan.FromMinutes(1));
    await transport.LivenessWatchdog.ProbeAsync();
    await Assert.That(recoveryCalls).Count().IsEqualTo(1);
  }

  private static TransportDestination _destination() => new("liveness-topic", "liveness-sub");

  /// <summary>
  /// Transport wired with a raisable client, a backlog-bearing admin client (5 messages
  /// waiting on every subscription), a FakeTimeProvider, and a counting recovery handler.
  /// Auto-provisioning stays enabled so the admin fake also exercises Track-on-subscribe
  /// through the real provisioning path.
  /// </summary>
  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time, List<int> RecoveryCalls) _createTransport(
    bool enableSessions,
    int slots = 200) {
    var client = new RaisableServiceBusClient();
    client.PeekableMessages.Add(ServiceBusModelFactory.ServiceBusReceivedMessage(sequenceNumber: 1));
    var time = new FakeTimeProvider();
    var adminClient = new RecordingProvisioningAdminClient {
      ActiveMessageCountResult = 5
    };
    var options = new AzureServiceBusOptions {
      EnableSessions = enableSessions,
      EnableReceiveLivenessWatchdog = true,
      ReceiveLivenessSilenceThreshold = _threshold,
      ReceiveLivenessStallConfirmation = _confirmation,
      ReceiveLivenessRecoverySpread = TimeSpan.Zero,
      AcceptorEvaluationInterval = TimeSpan.FromHours(24),
      MaxConcurrentSessions = slots,
      MaxConcurrentCalls = slots,
      // Park the periodic loop far beyond any Advance() in these tests: sweeps must
      // happen only through the explicit ProbeAsync calls so assertions are exact.
      ReceiveLivenessProbeInterval = TimeSpan.FromHours(24)
    };
    var transport = new AzureServiceBusTransport(
      client,
      _combinedOptions,
      options,
      NullLogger<AzureServiceBusTransport>.Instance,
      adminClient,
      timeProvider: time);
    var recoveryCalls = new List<int>();
    transport.SetRecoveryHandler(_ => { recoveryCalls.Add(1); return Task.CompletedTask; });
    return (transport, client, time, recoveryCalls);
  }
}
