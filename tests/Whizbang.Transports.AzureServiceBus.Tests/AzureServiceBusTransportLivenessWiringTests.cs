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
/// <para>
/// Wiring tests for the transport's <see cref="ReceiveLivenessWatchdog"/> integration:
/// construction gating (option + admin client), Track-on-subscribe, RecordActivity on every
/// receive path (batch session, batch non-session, legacy session, legacy non-session),
/// recovery-handler invocation on a detected stall, and disposal.
/// </para>
/// <para>Uses the shared raisable client/processor doubles — no broker, no real time.</para>
/// </summary>
[Timeout(60_000)]
public class AzureServiceBusTransportLivenessWiringTests {
  private static readonly JsonSerializerOptions _combinedOptions = JsonContextRegistry.CreateCombinedOptions();
  private static readonly TimeSpan _threshold = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan _pastThreshold = TimeSpan.FromMinutes(6);
  private static readonly TimeSpan _confirmation = TimeSpan.FromMinutes(10);

  // ===== Construction gating =====

  [Test]
  public async Task Constructor_AdminClientPresentAndWatchdogEnabled_CreatesWatchdogAsync() {
    var (transport, _, _, _) = _createTransport(enableSessions: true);

    await Assert.That(transport.LivenessWatchdog).IsNotNull()
      .Because("with an admin client available the transport can distinguish idle from stalled, so the watchdog is active by default");
  }

  [Test]
  public async Task Constructor_NoAdminClient_DoesNotCreateWatchdogAsync() {
    var client = new RaisableServiceBusClient();
    var transport = new AzureServiceBusTransport(
      client,
      _combinedOptions,
      new AzureServiceBusOptions { AutoProvisionInfrastructure = false },
      NullLogger<AzureServiceBusTransport>.Instance);

    await Assert.That(transport.LivenessWatchdog).IsNull()
      .Because("without an admin client a silent subscription cannot be distinguished from an idle one — silence-only recovery would restart healthy idle services");
  }

  [Test]
  public async Task Constructor_WatchdogDisabled_DoesNotCreateWatchdogAsync() {
    var (transport, _, _, _) = _createTransport(enableSessions: true, enableWatchdog: false);

    await Assert.That(transport.LivenessWatchdog).IsNull();
  }

  /// <summary>A transport without a watchdog receives, tracks nothing and completes each message all the same.</summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Receive_WithoutAWatchdog_HandlesAndCompletesTheMessageAsync(bool enableSessions) {
    var (transport, client, _, _) = _createTransport(enableSessions, enableWatchdog: false);
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions { BatchSize = 1 });
    var message = AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope());

    if (enableSessions) {
      var receiver = new RecordingTransportSessionReceiver();
      await client.LastSessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(message, receiver));
      await Assert.That(receiver.Completed).Count().IsEqualTo(1);
    } else {
      var receiver = new RecordingTransportReceiver();
      await client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(message, receiver));
      await receiver.CompletedSignal.Task;
      await Assert.That(receiver.Completed).Count().IsEqualTo(1);
    }
  }

  // ===== Receive paths record activity; silence past threshold recovers =====

  [Test]
  public async Task BatchSessionReceive_RecordsActivityAndSilenceTriggersRecoveryAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());

    // Silence accrues, then a message arrives: the receive must reset the window.
    time.Advance(_pastThreshold);
    await client.LastSessionProcessor!.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()),
        new RecordingTransportSessionReceiver()));
    await transport.LivenessWatchdog!.ProbeAsync();
    await Assert.That(recoveryCalls.Count).IsEqualTo(0)
      .Because("a message pumped through the session batch path must record receive activity");

    // No further receives: the next sweep past the threshold detects the stall.
    time.Advance(_pastThreshold);
    await _confirmStallAsync(transport, time);
    await Assert.That(recoveryCalls.Count).IsEqualTo(1)
      .Because("silent past the threshold with backlog present must invoke the transport's recovery handler");
  }

  [Test]
  public async Task BatchNonSessionReceive_RecordsActivityAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: false);
    await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());

    time.Advance(_pastThreshold);
    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()),
        new RecordingTransportReceiver()));
    await transport.LivenessWatchdog!.ProbeAsync();

    await Assert.That(recoveryCalls.Count).IsEqualTo(0)
      .Because("a message enqueued through the non-session batch path must record receive activity");
  }

  [Test]
  public async Task LegacySessionReceive_RecordsActivityAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());

    time.Advance(_pastThreshold);
    await client.LastSessionProcessor!.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()),
        new RecordingTransportSessionReceiver()));
    await transport.LivenessWatchdog!.ProbeAsync();

    await Assert.That(recoveryCalls.Count).IsEqualTo(0);
  }

  [Test]
  public async Task LegacyNonSessionReceive_RecordsActivityAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: false);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());

    time.Advance(_pastThreshold);
    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()),
        new RecordingTransportReceiver()));
    await transport.LivenessWatchdog!.ProbeAsync();

    await Assert.That(recoveryCalls.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Subscribe_WithoutReceives_SilencePastThresholdInvokesRecoveryHandlerAsync() {
    var (transport, _, time, recoveryCalls) = _createTransport(enableSessions: true);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());

    time.Advance(_pastThreshold);
    await _confirmStallAsync(transport, time);

    await Assert.That(recoveryCalls.Count).IsEqualTo(1)
      .Because("Track-on-subscribe is the baseline: a subscription that never receives while backlog exists is stalled from birth");
  }

  // ===== A message stuck while its subscription keeps receiving others (#3462) =====

  /// <summary>
  /// Every receive path says which message it received: receiving the suspected one ends the suspicion, and receiving
  /// another one does not.
  /// </summary>
  [Test]
  [Arguments(true, true)]
  [Arguments(true, false)]
  [Arguments(false, true)]
  [Arguments(false, false)]
  public async Task EveryReceivePath_OnlyTheSuspectedMessageEndsTheSuspicionAsync(bool enableSessions, bool batch) {
    await Assert.That(await _recoveriesAfterReceivingAsync(enableSessions, batch, sequenceNumber: 1)).IsEqualTo(0)
      .Because("the suspected message was received here, so it is being handled");
    await Assert.That(await _recoveriesAfterReceivingAsync(enableSessions, batch, sequenceNumber: 2)).IsEqualTo(1)
      .Because("another message received says nothing about the one that is stuck");
  }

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

  /// <summary>
  /// Suspects message 1, receives <paramref name="sequenceNumber"/> through the given path, lets the confirmation time
  /// pass and returns how many recoveries the next sweep made.
  /// </summary>
  private static async Task<int> _recoveriesAfterReceivingAsync(bool enableSessions, bool batch, long sequenceNumber) {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions);
    if (batch) {
      await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());
    } else {
      await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    }
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();
    time.Advance(_confirmation);

    var message = AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), sequenceNumber: sequenceNumber);
    if (enableSessions) {
      await client.LastSessionProcessor!.RaiseSessionMessageAsync(
        AsbTransportTestData.SessionArgs(message, new RecordingTransportSessionReceiver()));
    } else {
      await client.LastProcessor!.RaiseMessageAsync(
        AsbTransportTestData.MessageArgs(message, new RecordingTransportReceiver()));
    }
    await transport.LivenessWatchdog.ProbeAsync();
    return recoveryCalls.Count;
  }

  // ===== Waiting for a free slot is not being stuck (#3462) =====

  /// <summary>
  /// The sessions a processor holds, idle or working, are its slots in use: accepted by the initializing hook, kept by
  /// each delivery, freed by the closing hook. The confirmation clock starts when one frees.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task SessionSubscription_EverySlotHeld_CountsTheStallFromTheSlotThatFreesAsync(bool adaptiveAcceptors) {
    var (transport, client, time, recoveryCalls) = _createTransport(
      enableSessions: true, adaptiveAcceptors: adaptiveAcceptors, slots: 2);
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());
    var processor = client.LastSessionProcessor!;
    await processor.RaiseSessionInitializingAsync(_session("s1"));
    await processor.RaiseSessionInitializingAsync(_session("s2"));
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();

    // Nine minutes after they were accepted each session is delivered another message, so both slots are still at work.
    time.Advance(TimeSpan.FromMinutes(3));
    await processor.RaiseSessionMessageAsync(_delivery("s1"));
    await processor.RaiseSessionMessageAsync(_delivery("s2"));
    time.Advance(TimeSpan.FromMinutes(9));
    await transport.LivenessWatchdog.ProbeAsync();
    await Assert.That(recoveryCalls).IsEmpty()
      .Because("the message waited twelve minutes, and both slots were in use for all of them");

    await processor.RaiseSessionClosingAsync(_session("s1"));
    time.Advance(_confirmation - TimeSpan.FromMinutes(1));
    await transport.LivenessWatchdog.ProbeAsync();
    await Assert.That(recoveryCalls).IsEmpty();

    time.Advance(TimeSpan.FromMinutes(1));
    await transport.LivenessWatchdog.ProbeAsync();
    await Assert.That(recoveryCalls).Count().IsEqualTo(1)
      .Because("with a slot free for the whole confirmation time nothing explains the wait");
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

  private static ProcessSessionEventArgs _session(string id) =>
    new(new RecordingTransportSessionReceiver { HeldSessionId = id }, CancellationToken.None);

  private static ProcessSessionMessageEventArgs _delivery(string sessionId) =>
    AsbTransportTestData.SessionArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), sequenceNumber: 2),
      new RecordingTransportSessionReceiver { HeldSessionId = sessionId });

  // ===== A paused subscription is not a stall (#2406) =====

  /// <summary>
  /// A session subscription paused for longer than the silence threshold is not recovered: its silence is the pause, not
  /// a stall, so it is neither re-subscribed nor handed sessions while it stays paused.
  /// </summary>
  [Test]
  public async Task SessionSubscription_PausedPastTheSilenceThreshold_IsNotRecoveredAndTakesNoSessionsAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());
    var processor = client.LastSessionProcessor!;

    await subscription.PauseAsync();
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();

    await Assert.That(recoveryCalls.Count).IsEqualTo(0)
      .Because("a subscription paused on purpose is not a stall, so the watchdog must not re-subscribe it");
    await Assert.That(client.LastSessionProcessor).IsSameReferenceAs(processor)
      .Because("no replacement processor is created while the subscription is paused");
    await Assert.That(processor.StartProcessingAsyncCallCount).IsEqualTo(1)
      .Because("only the subscribe started the processor; nothing hands it sessions while it is paused");
  }

  /// <summary>A non-session subscription paused past the silence threshold is not recovered either.</summary>
  [Test]
  public async Task NonSessionSubscription_PausedPastTheSilenceThreshold_IsNotRecoveredAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: false);
    var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    var processor = client.LastProcessor!;

    await subscription.PauseAsync();
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();

    await Assert.That(recoveryCalls.Count).IsEqualTo(0);
    await Assert.That(processor.StartProcessingAsyncCallCount).IsEqualTo(1);
  }

  /// <summary>
  /// A subscription resumed after a long pause starts a fresh silence window: it is not recovered at once for the time it
  /// spent paused, and it is watched again from the resume on.
  /// </summary>
  [Test]
  public async Task Subscription_ResumedAfterALongPause_IsWatchedAgainFromAFreshWindowAsync() {
    var (transport, _, time, recoveryCalls) = _createTransport(enableSessions: true);
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());
    await subscription.PauseAsync();
    time.Advance(_pastThreshold);

    await subscription.ResumeAsync();
    await transport.LivenessWatchdog!.ProbeAsync();
    await Assert.That(recoveryCalls.Count).IsEqualTo(0)
      .Because("the silence window starts again at the resume, not at the pause");

    time.Advance(_pastThreshold);
    await _confirmStallAsync(transport, time);
    await Assert.That(recoveryCalls.Count).IsEqualTo(1)
      .Because("once resumed the subscription is watched again");
  }

  /// <summary>
  /// A subscription established again for the same entity is watched, even though the one it replaced was paused: the new
  /// subscription starts active, and pausing it again is what takes it off the watch.
  /// </summary>
  [Test]
  public async Task Subscription_EstablishedAgainAfterAPausedOne_IsWatchedAsync() {
    var (transport, _, time, recoveryCalls) = _createTransport(enableSessions: true);
    var paused = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    await paused.PauseAsync();

    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    time.Advance(_pastThreshold);
    await _confirmStallAsync(transport, time);

    await Assert.That(recoveryCalls.Count).IsEqualTo(1);
  }

  // ===== Only the stalled subscription is recovered (#3331) =====

  /// <summary>
  /// A stalled subscription whose caller listens for its disconnect is reported as disconnected, which replaces that one
  /// subscription; the recovery handler, which re-establishes every subscription, is not called.
  /// </summary>
  [Test]
  public async Task StalledSubscription_WithADisconnectListener_IsTheOnlyOneReportedAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    var stalled = await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination("stalled-topic"), new TransportBatchOptions());
    var busy = await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination("busy-topic"), new TransportBatchOptions());
    var busyProcessor = client.LastSessionProcessor!;
    var reported = new List<string>();
    stalled.OnDisconnected += (_, args) => reported.Add(args.Reason);
    busy.OnDisconnected += (_, args) => reported.Add(args.Reason);

    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();
    time.Advance(_confirmation);
    // The fake broker has the same oldest message on both; the busy subscription is the one that receives it.
    await busyProcessor.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(
        AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), sequenceNumber: 1),
        new RecordingTransportSessionReceiver()));
    await transport.LivenessWatchdog.ProbeAsync();

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0]).Contains("stalled-topic/liveness-sub");
    await Assert.That(stalled.Disconnection!.IsApplicationInitiated).IsFalse();
    await Assert.That(busy.Disconnection).IsNull()
      .Because("a subscription that is receiving keeps the messages it is handling");
    await Assert.That(recoveryCalls).IsEmpty()
      .Because("the recovery handler would dispose and restart every subscription of the instance");
  }

  /// <summary>A subscription its application disposed is not brought back: its silence is the disposal.</summary>
  [Test]
  public async Task DisposedSubscription_SilentWithABacklog_IsNotRecoveredAsync() {
    var (transport, _, time, recoveryCalls) = _createTransport(enableSessions: true);
    var subscription = await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    subscription.Dispose();

    time.Advance(_pastThreshold);
    await _confirmStallAsync(transport, time);

    await Assert.That(recoveryCalls).IsEmpty();
  }

  /// <summary>
  /// The oldest waiting message is the first one a receiver could still be given: a deferred message is on the
  /// subscription but is not in its active count and never delivered, so it is passed over.
  /// </summary>
  [Test]
  public async Task OldestWaitingMessage_DeferredMessagesAhead_AreNotTheStuckMessageAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    client.PeekableMessages.Clear();
    client.PeekableMessages.AddRange([_message(1, ServiceBusMessageState.Deferred), _message(2, ServiceBusMessageState.Deferred), _message(3)]);
    time.Advance(_pastThreshold);
    await transport.LivenessWatchdog!.ProbeAsync();

    // Another instance handles message 3 and message 4 arrives; the deferred ones stay.
    client.PeekableMessages.RemoveAt(2);
    client.PeekableMessages.Add(_message(4));
    time.Advance(_confirmation);
    await transport.LivenessWatchdog.ProbeAsync();

    await Assert.That(recoveryCalls).IsEmpty()
      .Because("the oldest deliverable message changed, so the subscription is being received from");
  }

  /// <summary>The counted messages were settled before the peek: with nothing left waiting there is no stall to confirm.</summary>
  [Test]
  public async Task OldestWaitingMessage_NothingLeftToPeek_IsNotAStallAsync() {
    var (transport, client, time, recoveryCalls) = _createTransport(enableSessions: true);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());
    client.PeekableMessages.Clear();
    time.Advance(_pastThreshold);

    await _confirmStallAsync(transport, time);

    await Assert.That(recoveryCalls).IsEmpty();
  }

  // ===== Disposal =====

  [Test]
  public async Task DisposeAsync_WithActiveWatchdog_CompletesAsync() {
    var (transport, _, _, _) = _createTransport(enableSessions: true);
    await transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());

    await transport.DisposeAsync();

    // Completing without a hang is the core assertion (class Timeout enforces it):
    // transport disposal must stop the started watchdog loop.
    await Assert.That(transport.LivenessWatchdog).IsNotNull();
  }

  /// <summary>One sweep to suspect the silent subscription, and one after the confirmation time to confirm the stall.</summary>
  private static async Task _confirmStallAsync(AzureServiceBusTransport transport, FakeTimeProvider time) {
    await transport.LivenessWatchdog!.ProbeAsync();
    time.Advance(_confirmation);
    await transport.LivenessWatchdog.ProbeAsync();
  }

  private static ServiceBusReceivedMessage _message(long sequenceNumber, ServiceBusMessageState state = ServiceBusMessageState.Active) =>
    ServiceBusModelFactory.ServiceBusReceivedMessage(
      body: null, messageId: null, partitionKey: null, viaPartitionKey: null, sessionId: null, replyToSessionId: null,
      timeToLive: default, correlationId: null, subject: null, to: null, contentType: null, replyTo: null,
      scheduledEnqueueTime: default, properties: null, lockTokenGuid: Guid.Empty, deliveryCount: 0, lockedUntil: default,
      sequenceNumber: sequenceNumber, deadLetterSource: null, enqueuedSequenceNumber: 0, enqueuedTime: default,
      serviceBusMessageState: state);

  private static TransportDestination _destination(string topic = "liveness-topic") => new(topic, "liveness-sub");

  /// <summary>
  /// Transport wired with a raisable client, a backlog-bearing admin client (5 messages
  /// waiting on every subscription), a FakeTimeProvider, and a counting recovery handler.
  /// Auto-provisioning stays enabled so the admin fake also exercises Track-on-subscribe
  /// through the real provisioning path.
  /// </summary>
  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time, List<int> RecoveryCalls) _createTransport(
    bool enableSessions,
    bool enableWatchdog = true,
    bool adaptiveAcceptors = true,
    int slots = 200) {
    var client = new RaisableServiceBusClient();
    client.PeekableMessages.Add(_message(1));
    var time = new FakeTimeProvider();
    var adminClient = new RecordingProvisioningAdminClient {
      ActiveMessageCountResult = 5
    };
    var options = new AzureServiceBusOptions {
      EnableSessions = enableSessions,
      EnableReceiveLivenessWatchdog = enableWatchdog,
      ReceiveLivenessSilenceThreshold = _threshold,
      ReceiveLivenessStallConfirmation = _confirmation,
      ReceiveLivenessRecoverySpread = TimeSpan.Zero,
      EnableAdaptiveAcceptors = adaptiveAcceptors,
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
