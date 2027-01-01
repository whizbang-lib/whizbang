// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// <para>
/// Unit tests for <see cref="ReceiveLivenessWatchdog"/> — the consume-liveness guard that
/// detects a receiver that has gone silent while its subscription still has a backlog
/// (a dropped session receiver link presents exactly this way: no errors, no receives,
/// healthy process), tells it from a message another instance is handling (#3331), and recovers it.
/// </para>
/// <para>
/// All time flows through FakeTimeProvider, and the broker is a list of the messages waiting on
/// each subscription, so every test is deterministic: no real clocks, no broker.
/// </para>
/// </summary>
[Timeout(60_000)]
public class ReceiveLivenessWatchdogTests {
  private static readonly TimeSpan _threshold = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan _interval = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan _confirmation = TimeSpan.FromMinutes(10);
  private static readonly TimeSpan _busyCheck = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan _pastThreshold = _threshold + TimeSpan.FromSeconds(1);

  // ===== The three outcomes a silent subscription with a backlog can have (#3331) =====

  /// <summary>
  /// A message that reaches a quiet subscription just as it is probed, and is received before the next sweep, is not a
  /// stall: one reading never recovers anything.
  /// </summary>
  [Test]
  public async Task ProbeAsync_MessageArrivesAsTheSubscriptionIsProbedThenIsReceived_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    fixture.Broker("topic-a", "sub-a").Add(100);

    await fixture.Watchdog.ProbeAsync();
    fixture.Broker("topic-a", "sub-a").Clear();
    fixture.Watchdog.RecordActivity("topic-a", "sub-a", 100);
    fixture.Time.Advance(_interval);
    await fixture.Watchdog.ProbeAsync();
    // Long after, the same subscription is quiet again: the old suspicion must not count toward a new one.
    fixture.Time.Advance(_confirmation);
    fixture.Broker("topic-a", "sub-a").Add(101);
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("a message counted before it was received is a healthy arrival, not a stalled receiver");
    await Assert.That(fixture.Logger.Count(LogLevel.Information, "no longer suspected")).IsEqualTo(1)
      .Because("the receive ends the suspicion the first sweep raised, and says so");
  }

  /// <summary>
  /// Another instance holding one message across several sweeps is not a stall: a peek returns locked messages, so the
  /// message stays the oldest until it is settled, and only outliving the longest hold tells it from a stuck one.
  /// </summary>
  [Test]
  public async Task ProbeAsync_AnotherInstanceHoldsOneMessageAcrossSeveralSweeps_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Time.Advance(_pastThreshold);

    // Held for one sweep less than the confirmation time, then completed by the other instance.
    for (var held = TimeSpan.Zero; held < _confirmation; held += _interval) {
      await fixture.Watchdog.ProbeAsync();
      fixture.Time.Advance(_interval);
    }
    fixture.Broker("topic-a", "sub-a").Clear();
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("a message one receiver may still hold a lock on is being handled, whichever instance holds it");
  }

  /// <summary>
  /// Another instance keeping a steady backlog moving is not a stall, however long it lasts: the count never reaches
  /// zero, but the oldest waiting message keeps changing.
  /// </summary>
  [Test]
  public async Task ProbeAsync_AnotherInstanceKeepsASteadyBacklogMoving_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Watchdog.Track("topic-a", "sub-a");
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.AddRange([100, 101, 102]);
    fixture.Time.Advance(_pastThreshold);

    for (var next = 103; next < 163; next++) {
      await fixture.Watchdog.ProbeAsync();
      // One handled, one arrived: always three waiting.
      waiting.RemoveAt(0);
      waiting.Add(next);
      fixture.Time.Advance(_interval);
    }

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("an hour of a constant count is an hour of messages being handled when the oldest one keeps changing");
    await Assert.That(fixture.Logger.Contains(LogLevel.Information, "no longer suspected")).IsTrue();
  }

  /// <summary>
  /// A receiver that is really stalled is recovered: the same message stays the oldest past the confirmation time. The
  /// delay is the one the option documents: the silence threshold, then the confirmation time, each found by the sweep
  /// that follows it.
  /// </summary>
  [Test]
  public async Task ProbeAsync_BacklogStaysPastTheConfirmationTime_RecoversAtTheDocumentedDelayAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").AddRange([100, 101]);
    fixture.Watchdog.Track("topic-a", "sub-a");
    var trackedAt = fixture.Time.GetUtcNow();

    var longest = _threshold + _confirmation + _interval + _interval;
    while (fixture.Recovered.Count == 0 && fixture.Time.GetUtcNow() - trackedAt < longest) {
      fixture.Time.Advance(_interval);
      await fixture.Watchdog.ProbeAsync();
    }

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"])
      .Because("no receiver can hold a message past the confirmation time, so nobody is receiving it");
    await Assert.That(fixture.Time.GetUtcNow() - trackedAt).IsEqualTo(_threshold + _confirmation)
      .Because("the detection delay is the silence threshold plus the confirmation time when sweeps land on both");
    await Assert.That(fixture.Logger.Contains(LogLevel.Information, "suspected")).IsTrue();
    await Assert.That(fixture.Logger.Contains(LogLevel.Warning, "stall detected on topic-a/sub-a")).IsTrue();
  }

  /// <summary>
  /// The next message to stall is a new suspicion with a full confirmation time of its own, not the rest of the last
  /// one's.
  /// </summary>
  [Test]
  public async Task ProbeAsync_OldestMessageChangesThenSticks_IsConfirmedFromTheNewOneAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.AddRange([100, 101]);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();

    waiting.RemoveAt(0);
    fixture.Time.Advance(_confirmation);
    await fixture.Watchdog.ProbeAsync();
    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("a message was handled in between, so somebody was receiving");

    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    await Assert.That(fixture.Recovered).IsEmpty();
    fixture.Time.Advance(_confirmation);
    await fixture.Watchdog.ProbeAsync();
    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
  }

  /// <summary>The oldest waiting message is looked up from the suspected one, so the answer is about that message.</summary>
  [Test]
  public async Task ProbeAsync_WhileSuspected_PeeksFromTheSuspectedMessageAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);

    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_interval);
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.PeekedFrom).IsEquivalentTo(new long?[] { null, 100L });
  }

  /// <summary>The count and the peek are two reads: a message settled between them leaves nothing to suspect.</summary>
  [Test]
  public async Task ProbeAsync_CountedMessageIsGoneWhenPeeked_SuspectsNothingAsync() {
    var fixture = new WatchdogFixture { CountOverride = 1 };
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);

    await fixture.Watchdog.ProbeAsync();
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(1)
      .Because("nothing waiting restarts the silence window, as an empty backlog does");
    await Assert.That(fixture.Logger.Count(LogLevel.Information, "suspected")).IsEqualTo(0);
  }

  /// <summary>The suspected message received while the sweep was reading the broker wins over what the sweep read.</summary>
  [Test]
  public async Task ProbeAsync_MessageReceivedWhileTheBrokerIsRead_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);
    fixture.OnPeek = () => fixture.Watchdog.RecordActivity("topic-a", "sub-a", 100);

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEmpty();
  }

  /// <summary>A subscription paused while the sweep was reading the broker is not recovered either (#2406).</summary>
  [Test]
  public async Task ProbeAsync_PausedWhileTheBrokerIsRead_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);
    fixture.OnPeek = () => fixture.Watchdog.Pause("topic-a", "sub-a");

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEmpty();
  }

  // ===== A message stuck while its subscription keeps receiving others (#3462) =====

  /// <summary>
  /// The confirmation follows the message: receives of other messages say nothing about it, so the stall is confirmed
  /// once the same message has been the oldest for the confirmation time, counted from when it was first seen.
  /// </summary>
  [Test]
  public async Task ProbeAsync_SameMessageStaysTheOldestWhileOthersAreReceived_RecoversOnceConfirmedAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    var suspectedAt = fixture.Time.GetUtcNow();

    for (var next = 101; fixture.Recovered.Count == 0 && next < 161; next++) {
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", next);
    }

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"])
      .Because("no receiver can hold a message past the confirmation time, whatever else the subscription receives");
    await Assert.That(fixture.Time.GetUtcNow() - suspectedAt).IsEqualTo(_confirmation)
      .Because("receives of other messages must not restart the count");
  }

  /// <summary>
  /// A subscription that is never silent for a full window is covered too, at a delay the options document: the busy
  /// check finds the message, and the confirmation time runs from there.
  /// </summary>
  [Test]
  public async Task ProbeAsync_NeverSilentWithAStuckMessage_RecoversAtTheDocumentedDelayAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    var trackedAt = fixture.Time.GetUtcNow();

    for (var next = 101; fixture.Recovered.Count == 0 && next < 161; next++) {
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", next);
    }

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
    await Assert.That(fixture.Time.GetUtcNow() - trackedAt).IsEqualTo(_busyCheck + _confirmation)
      .Because("the delay is the busy check interval plus the confirmation time when sweeps land on both");
    await Assert.That(fixture.Logger.Contains(LogLevel.Warning, "stall detected on topic-a/sub-a")).IsTrue();
  }

  /// <summary>A busy subscription whose backlog moves is never recovered, and its routine checks are not reported as suspicions.</summary>
  [Test]
  public async Task ProbeAsync_OldestMessageChangesWhileOthersAreReceived_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.AddRange([100, 101, 102]);
    fixture.Watchdog.Track("topic-a", "sub-a");

    for (var next = 103; next < 223; next++) {
      // The oldest is received by another instance, and this one receives the one after it.
      waiting.RemoveAt(0);
      waiting.Add(next);
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", waiting[0] + 1);
    }

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("two hours of a constant count is a backlog that moves when the oldest message keeps changing");
    await Assert.That(fixture.Logger.Count(LogLevel.Information, "suspected")).IsEqualTo(0)
      .Because("checking a subscription that is receiving is routine, so nothing tells an operator it is suspected");
  }

  /// <summary>
  /// A busy, healthy subscription costs one read of the broker per busy check interval, not one per sweep.
  /// </summary>
  [Test]
  public async Task ProbeAsync_BusyHealthySubscription_ReadsTheBrokerOncePerBusyCheckIntervalAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    for (var next = 101; next <= 160; next++) {
      waiting[0] = next;
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", next - 1);
    }

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(12)
      .Because("an hour of one-minute sweeps checks a receiving subscription every five minutes");
    await Assert.That(fixture.PeekedFrom).Count().IsEqualTo(12);
  }

  /// <summary>The interval between checks of a receiving subscription is the host's to set.</summary>
  [Test]
  public async Task ProbeAsync_BusyCheckIntervalSet_ChecksAReceivingSubscriptionThatOftenAsync() {
    var fixture = new WatchdogFixture(busyCheckInterval: TimeSpan.FromMinutes(20));
    fixture.Watchdog.Track("topic-a", "sub-a");

    for (var next = 101; next <= 160; next++) {
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", next);
    }

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(3);
  }

  /// <summary>
  /// The suspected message received by this instance is being handled, so it is not stuck: a message that fails and is
  /// delivered again keeps its place as the oldest, and each delivery starts the count again.
  /// </summary>
  [Test]
  public async Task ProbeAsync_OldestMessageIsDeliveredHereAgainAndAgain_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    for (var minute = 1; minute <= 60; minute++) {
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", minute % 8 == 0 ? 100 : 1000 + minute);
    }

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("a message this instance was given within the confirmation time is not one nobody receives");
  }

  /// <summary>
  /// On a receiving subscription the next oldest message is followed as soon as it is seen, so a message that sticks
  /// behind a healthy one is confirmed within the documented delay.
  /// </summary>
  [Test]
  public async Task ProbeAsync_NextOldestMessageSticksOnABusySubscription_IsConfirmedFromTheCheckThatFoundItAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.AddRange([100, 101]);
    fixture.Watchdog.Track("topic-a", "sub-a");
    var trackedAt = fixture.Time.GetUtcNow();

    for (var minute = 1; fixture.Recovered.Count == 0 && minute < 60; minute++) {
      if (minute == 6) {
        waiting.RemoveAt(0);   // handled by another instance, one sweep after the check that saw it
      }
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", 1000 + minute);
    }

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
    await Assert.That(fixture.Time.GetUtcNow() - trackedAt).IsEqualTo(_busyCheck + _busyCheck + _confirmation)
      .Because("the second check finds the new oldest message and its confirmation time starts there");
  }

  /// <summary>Another message received while the broker is read does not hide the stuck one: on a busy subscription one always is.</summary>
  [Test]
  public async Task ProbeAsync_AnotherMessageReceivedWhileTheBrokerIsRead_StillRecoversAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);
    fixture.OnPeek = () => fixture.Watchdog.RecordActivity("topic-a", "sub-a", 101);

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
  }

  /// <summary>A broker that cannot be read is not asked again on every sweep while the subscription is receiving.</summary>
  [Test]
  public async Task ProbeAsync_BrokerReadFailsOnABusySubscription_WaitsForTheNextBusyCheckAsync() {
    var fixture = new WatchdogFixture { FailingTopic = "topic-a" };
    fixture.Watchdog.Track("topic-a", "sub-a");

    for (var next = 101; next <= 110; next++) {
      await fixture.ReceiveThenSweepAsync("topic-a", "sub-a", next);
    }

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(2);
  }

  /// <summary>An interval of zero would read the broker on every sweep and a negative one is no interval, so both are refused.</summary>
  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task Constructor_BusyCheckIntervalNotPositive_ThrowsNamingTheOptionAsync(int seconds) {
    await Assert.That(() => new WatchdogFixture(busyCheckInterval: TimeSpan.FromSeconds(seconds)))
      .Throws<ArgumentOutOfRangeException>()
      .WithMessageContaining(nameof(AzureServiceBusOptions.ReceiveLivenessBusyCheckInterval));
  }

  // ===== Waiting for a free slot is not being stuck (#3462) =====

  /// <summary>
  /// A deep backlog: every slot works, and the oldest message waits an hour for one. Nothing is recovered, the broker is
  /// read no more often, and an operator is told once why the message waits.
  /// </summary>
  [Test]
  public async Task ProbeAsync_DeepBacklogWithEverySlotBusyForAnHour_DoesNotRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Slots.Hold("session-0");
    fixture.Slots.Hold("session-1");
    fixture.Watchdog.Track("topic-a", "sub-a", fixture.Slots);

    await fixture.RunMinutesAsync(60, minute => {
      // One session ends and the slot goes to the next one; the other session is delivered its next message.
      fixture.Slots.Release($"session-{minute - 1}");
      fixture.Slots.Hold($"session-{minute + 1}");
      fixture.Slots.Hold($"session-{minute}");
    });

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("an instance with no room to take a message cannot have failed to receive it");
    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(12);
    await Assert.That(fixture.Logger.Count(LogLevel.Information, "waiting for a slot")).IsEqualTo(1);
  }

  /// <summary>The same message, with a slot free the whole time, is stuck: nothing explains its wait.</summary>
  [Test]
  public async Task ProbeAsync_SameOldestMessageWithASlotFree_RecoversAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a", fixture.Slots);

    await fixture.RunMinutesAsync(16, _ => fixture.Slots.Hold("session-0"));

    await Assert.That(fixture.RecoveredAtMinute).IsEquivalentTo([15]);
    await Assert.That(fixture.Logger.Count(LogLevel.Information, "waiting for a slot")).IsEqualTo(0);
  }

  /// <summary>The confirmation clock starts at the moment a slot frees, not when the message was first seen.</summary>
  [Test]
  public async Task ProbeAsync_SlotsFullThenFreed_CountsFromTheMomentTheyFreedAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a", fixture.Slots);

    await fixture.RunMinutesAsync(50, minute => {
      fixture.Slots.Hold("session-0");
      if (minute < 32) {
        fixture.Slots.Hold("session-1");
      } else if (minute == 32) {
        fixture.Slots.Release("session-1");
      }
    });

    await Assert.That(fixture.RecoveredAtMinute).IsEquivalentTo([42])
      .Because("a slot freed in minute 32, and the message was still not received ten minutes later");
  }

  /// <summary>
  /// Handlers that hang on every slot do not hide the stall: a slot counts as busy only for as long as a receiver can hold
  /// a message, so the clock runs from then on and the stall is reported and recovered.
  /// </summary>
  [Test]
  public async Task ProbeAsync_EverySlotHung_IsStillReportedAndRecoveredAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Slots.Hold("session-0");
    fixture.Slots.Hold("session-1");
    fixture.Watchdog.Track("topic-a", "sub-a", fixture.Slots);

    for (var minute = 1; minute <= 20; minute++) {
      fixture.Time.Advance(_interval);
      await fixture.Watchdog.ProbeAsync();
    }

    await Assert.That(fixture.RecoveredAtMinute).IsEquivalentTo([20])
      .Because("the longest hold explains ten minutes of waiting, and the confirmation time runs after it");
    await Assert.That(fixture.Logger.Contains(LogLevel.Warning, "stall detected on topic-a/sub-a")).IsTrue();
  }

  /// <summary>A resumed subscription has the slots it had: its processor and the sessions it may hold are the same.</summary>
  [Test]
  public async Task Resume_KeepsTheSubscriptionsSlotsAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a", fixture.Slots);
    fixture.Watchdog.Pause("topic-a", "sub-a");
    fixture.Watchdog.Resume("topic-a", "sub-a");

    await fixture.RunMinutesAsync(30, _ => {
      fixture.Slots.Hold("session-0");
      fixture.Slots.Hold("session-1");
    });

    await Assert.That(fixture.Recovered).IsEmpty();
  }

  // ===== A recovery that did not help (#3462) =====

  /// <summary>
  /// While the same message stays the oldest, each recovery waits twice as long as the one before, up to the cap, and
  /// says that the last one did not help.
  /// </summary>
  [Test]
  public async Task ProbeAsync_RecoveryDoesNotHelp_WaitsTwiceAsLongBeforeEachFurtherOneAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(215);

    // Each wait is the busy check that finds the message again (5), then 10, 20, 40 and the cap of 60 minutes twice.
    await Assert.That(string.Join(',', fixture.RecoveredAtMinute)).IsEqualTo("15,40,85,150,215");
    await Assert.That(fixture.Logger.Count(LogLevel.Warning, "did not help")).IsEqualTo(4)
      .Because("every recovery but the last has been found not to have helped");
  }

  /// <summary>A cap below the confirmation time never shortens it.</summary>
  [Test]
  public async Task ProbeAsync_MaxRecoveryDelayBelowTheConfirmationTime_KeepsTheConfirmationTimeAsync() {
    var fixture = new WatchdogFixture(maxRecoveryDelay: TimeSpan.FromMinutes(1));
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(30);

    await Assert.That(string.Join(',', fixture.RecoveredAtMinute)).IsEqualTo("15,30");
  }

  /// <summary>The growing delay is about one message: once it is received, a later stall on it is a new one.</summary>
  [Test]
  public async Task ProbeAsync_MessageReceivedAfterARecovery_StartsOverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(30, minute => {
      if (minute == 16) {
        fixture.Watchdog.RecordActivity("topic-a", "sub-a", 100);
      }
    });

    await Assert.That(string.Join(',', fixture.RecoveredAtMinute)).IsEqualTo("15,30");
    await Assert.That(fixture.Logger.Count(LogLevel.Warning, "did not help")).IsEqualTo(0);
  }

  /// <summary>Another message stuck after a recovery is a new stall, and the recovery did help the first one.</summary>
  [Test]
  public async Task ProbeAsync_AnotherMessageSticksAfterARecovery_StartsOverAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.AddRange([100, 101]);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(30, minute => {
      if (minute == 16) {
        waiting.RemoveAt(0);
      }
    });

    await Assert.That(string.Join(',', fixture.RecoveredAtMinute)).IsEqualTo("15,30");
    await Assert.That(fixture.Logger.Count(LogLevel.Warning, "did not help")).IsEqualTo(0);
  }

  /// <summary>A subscription found with nothing waiting has recovered, whatever waits on it later.</summary>
  [Test]
  public async Task ProbeAsync_NothingWaitsAfterARecovery_StartsOverAsync() {
    var fixture = new WatchdogFixture();
    var waiting = fixture.Broker("topic-a", "sub-a");
    waiting.Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(35, minute => {
      if (minute == 16) {
        waiting.Clear();
      } else if (minute == 21) {
        waiting.Add(100);
      }
    });

    await Assert.That(string.Join(',', fixture.RecoveredAtMinute)).IsEqualTo("15,35");
  }

  // ===== Several instances on one subscription (#3462) =====

  /// <summary>
  /// Instances that share a subscription confirm the same stall, so each waits its own share of the spread longer: the
  /// first recovery frees the message before the next instance acts.
  /// </summary>
  [Test]
  public async Task ProbeAsync_TwoInstancesConfirmTheSameStall_OnlyTheFirstRecoversAsync() {
    var first = new WatchdogFixture(recoverySpread: TimeSpan.FromMinutes(2), recoveryDraw: 0);
    var second = new WatchdogFixture(recoverySpread: TimeSpan.FromMinutes(2), recoveryDraw: 0.5);
    first.Broker("topic-a", "sub-a").Add(100);
    second.Broker("topic-a", "sub-a").Add(100);
    first.OnRecover = () => {
      first.Broker("topic-a", "sub-a").Clear();
      second.Broker("topic-a", "sub-a").Clear();
    };
    first.Watchdog.Track("topic-a", "sub-a");
    second.Watchdog.Track("topic-a", "sub-a");

    for (var minute = 1; minute <= 30; minute++) {
      // The second instance sweeps first, so only its share of the spread holds it back.
      await second.RunMinutesAsync(1);
      await first.RunMinutesAsync(1);
    }

    await Assert.That(first.RecoveredAtMinute).IsEquivalentTo([15]);
    await Assert.That(second.Recovered).IsEmpty();
  }

  /// <summary>An instance whose share is half the spread recovers that much later.</summary>
  [Test]
  public async Task ProbeAsync_RecoverySpread_DelaysThisInstanceByItsShareAsync() {
    var fixture = new WatchdogFixture(recoverySpread: TimeSpan.FromMinutes(2), recoveryDraw: 0.5);
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(16);

    await Assert.That(fixture.RecoveredAtMinute).IsEquivalentTo([16]);
  }

  /// <summary>With no longest hold to confirm by, neither the spread nor the doubling turns "never" into a time.</summary>
  [Test]
  public async Task ProbeAsync_UnlimitedConfirmation_NeverRecoversAsync() {
    var fixture = new WatchdogFixture(confirmation: TimeSpan.MaxValue, recoverySpread: TimeSpan.FromMinutes(2), recoveryDraw: 0.5);
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");

    await fixture.RunMinutesAsync(120);

    await Assert.That(fixture.Recovered).IsEmpty();
  }

  [Test]
  public async Task Constructor_MaxRecoveryDelayNotPositive_ThrowsNamingTheOptionAsync() {
    await Assert.That(() => new WatchdogFixture(maxRecoveryDelay: TimeSpan.Zero))
      .Throws<ArgumentOutOfRangeException>()
      .WithMessageContaining(nameof(AzureServiceBusOptions.ReceiveLivenessMaxRecoveryDelay));
  }

  [Test]
  public async Task Constructor_RecoverySpreadNegative_ThrowsNamingTheOptionAsync() {
    await Assert.That(() => new WatchdogFixture(recoverySpread: TimeSpan.FromSeconds(-1)))
      .Throws<ArgumentOutOfRangeException>()
      .WithMessageContaining(nameof(AzureServiceBusOptions.ReceiveLivenessRecoverySpread));
  }

  // ===== The confirmation time =====

  /// <summary>
  /// With no setting, the confirmation time is the longest a receiver can hold a message: it renews the lock for the
  /// renewal time, and the last renewal lasts one lock duration more.
  /// </summary>
  [Test]
  [Arguments(5, 5, 10)]
  [Arguments(20, 1, 21)]
  [Arguments(0, 5, 5)]
  public async Task StallConfirmation_NotSet_IsTheLongestAReceiverCanHoldAMessageAsync(
      int renewalMinutes, int lockMinutes, int expectedMinutes) {
    var confirmation = ReceiveLivenessWatchdog.StallConfirmation(new AzureServiceBusOptions {
      MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(renewalMinutes),
      SubscriptionLockDuration = TimeSpan.FromMinutes(lockMinutes)
    });

    await Assert.That(confirmation).IsEqualTo(TimeSpan.FromMinutes(expectedMinutes));
  }

  /// <summary>
  /// Unlimited renewal gives no longest hold to derive from, so nothing is confirmed until the host says how long is
  /// too long.
  /// </summary>
  [Test]
  public async Task StallConfirmation_NotSetWithUnlimitedRenewal_NeverConfirmsAsync() {
    await Assert.That(ReceiveLivenessWatchdog.StallConfirmation(new AzureServiceBusOptions {
      MaxAutoLockRenewalDuration = Timeout.InfiniteTimeSpan
    })).IsEqualTo(TimeSpan.MaxValue);
    await Assert.That(ReceiveLivenessWatchdog.StallConfirmation(new AzureServiceBusOptions {
      MaxAutoLockRenewalDuration = TimeSpan.MaxValue
    })).IsEqualTo(TimeSpan.MaxValue);
  }

  [Test]
  public async Task StallConfirmation_Set_IsUsedAsItIsAsync() {
    var confirmation = ReceiveLivenessWatchdog.StallConfirmation(new AzureServiceBusOptions {
      ReceiveLivenessStallConfirmation = TimeSpan.FromSeconds(90),
      MaxAutoLockRenewalDuration = Timeout.InfiniteTimeSpan
    });

    await Assert.That(confirmation).IsEqualTo(TimeSpan.FromSeconds(90));
  }

  // ===== ProbeAsync: silence/backlog decision matrix =====

  [Test]
  public async Task ProbeAsync_ActivityWithinThreshold_DoesNotProbeBacklogOrRecoverAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_threshold - TimeSpan.FromSeconds(1));

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0)
      .Because("a subscription inside its silence threshold is presumed live, so the admin plane should not be queried");
    await Assert.That(fixture.Recovered).IsEmpty();
  }

  [Test]
  public async Task ProbeAsync_SilentPastThresholdWithoutBacklog_RebaselinesInsteadOfRecoveringAsync() {
    var fixture = new WatchdogFixture();
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEmpty()
      .Because("an idle subscription with an empty backlog is healthy, not stalled");
    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(1);
    await Assert.That(fixture.PeekedFrom).IsEmpty()
      .Because("an empty backlog has no oldest message to look up");

    // The empty-backlog check re-baselines the subscription: an immediate second sweep
    // must not query the admin plane again.
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(1)
      .Because("a healthy-idle verdict resets the silence window so quiet services do not hammer the admin API every sweep");
  }

  [Test]
  public async Task RecordActivity_ResetsSilenceWindowAsync() {
    // The check of a subscription that keeps receiving is parked, so only the silence window decides here.
    var fixture = new WatchdogFixture(busyCheckInterval: TimeSpan.FromHours(24));
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_threshold + TimeSpan.FromMinutes(30));

    fixture.Watchdog.RecordActivity("topic-a", "sub-a", 99);
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0)
      .Because("a received message ends the silence regardless of how long it lasted");
  }

  [Test]
  public async Task Track_ExistingSubscription_ResetsBaselineAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Time.Advance(_pastThreshold);

    fixture.Watchdog.Track("topic-a", "sub-a");
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0)
      .Because("re-tracking happens when a subscription is re-established — the new receiver starts with a fresh silence window");
  }

  [Test]
  public async Task ProbeAsync_NothingTracked_NoOpAsync() {
    var fixture = new WatchdogFixture();

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0);
    await Assert.That(fixture.Recovered).IsEmpty();
  }

  // ===== ProbeAsync: multi-subscription and failure behavior =====

  /// <summary>Only what is stalled is recovered: a healthy subscription keeps the messages it is handling (#3331).</summary>
  [Test]
  public async Task ProbeAsync_OneStalledAmongHealthySubscriptions_RecoversOnlyThatOneAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-b", "sub-b").Add(200);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Watchdog.Track("topic-b", "sub-b");
    fixture.Watchdog.Track("topic-c", "sub-c");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-b/sub-b"]);
  }

  [Test]
  public async Task ProbeAsync_TwoStalledSubscriptions_RecoversEachOnceAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Broker("topic-b", "sub-b").Add(200);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Watchdog.Track("topic-b", "sub-b");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);

    await fixture.Watchdog.ProbeAsync();
    // The recovered subscriptions get a fresh window: an immediate second sweep must not recover them again.
    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a", "topic-b/sub-b"]);
  }

  /// <summary>
  /// A host whose recovery re-establishes everything tracks every subscription again, so the second stalled one is
  /// already new when the sweep reaches it.
  /// </summary>
  [Test]
  public async Task ProbeAsync_RecoveryReestablishesEverySubscription_RunsOnceAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Broker("topic-b", "sub-b").Add(200);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Watchdog.Track("topic-b", "sub-b");
    fixture.OnRecover = () => {
      fixture.Watchdog.Track("topic-a", "sub-a");
      fixture.Watchdog.Track("topic-b", "sub-b");
    };
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);

    await fixture.Watchdog.ProbeAsync();

    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
  }

  /// <summary>
  /// A failed read says nothing either way: it neither recovers nor clears, it does not mask another subscription, and
  /// the suspicion it interrupted goes on from where it was.
  /// </summary>
  [Test]
  public async Task ProbeAsync_BrokerReadFails_KeepsTheSuspicionAndGoesOnToTheNextAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-broken", "sub-a").Add(100);
    fixture.Broker("topic-live", "sub-b").Add(200);
    fixture.Watchdog.Track("topic-broken", "sub-a");
    fixture.Watchdog.Track("topic-live", "sub-b");
    fixture.Time.Advance(_pastThreshold);
    await fixture.Watchdog.ProbeAsync();
    fixture.Time.Advance(_confirmation);
    fixture.FailingTopic = "topic-broken";

    await fixture.Watchdog.ProbeAsync();
    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-live/sub-b"])
      .Because("an unreadable subscription must not mask a genuine stall on another");

    fixture.FailingTopic = null;
    await fixture.Watchdog.ProbeAsync();
    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-live/sub-b", "topic-broken/sub-a"])
      .Because("the message was still the oldest once the broker could be read, so the stall is confirmed at once");
  }

  // ===== Periodic loop lifecycle =====

  [Test]
  public async Task Start_TimerTicks_RunSweepsAndRecoverTheStalledSubscriptionAsync() {
    var fixture = new WatchdogFixture(silenceThreshold: TimeSpan.FromSeconds(30), confirmation: _interval);
    fixture.Broker("topic-a", "sub-a").Add(100);
    var suspected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Logger.MessageLogged += (_, message) => {
      if (message.Contains("suspected", StringComparison.Ordinal)) {
        suspected.TrySetResult();
      }
    };
    fixture.OnRecover = () => recovered.TrySetResult();
    fixture.Watchdog.Track("topic-a", "sub-a");

    fixture.Watchdog.Start();

    // Start only parks the loop on the timer. Nothing may sweep before a tick — a watchdog that
    // probed on startup would query the admin plane once per process restart.
    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0)
      .Because("the sweep is driven by the probe interval, not by Start.");

    fixture.Time.Advance(_interval);
    await suspected.Task;
    fixture.Time.Advance(_interval);
    await recovered.Task;
    await fixture.Watchdog.DisposeAsync();

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(2)
      .Because("one tick is one sweep over the one tracked subscription — the loop must not fan a "
             + "single interval out into repeated admin-plane queries.");
    await Assert.That(fixture.Recovered).IsEquivalentTo(["topic-a/sub-a"]);
  }

  [Test]
  public async Task Start_CalledTwice_IsIdempotentAsync() {
    var fixture = new WatchdogFixture();

    fixture.Watchdog.Start();
    fixture.Watchdog.Start();

    await fixture.Watchdog.DisposeAsync();
    // Reaching this point without a hang or exception is the assertion: a second Start
    // must not spawn a second loop that dispose would fail to stop.
    await Assert.That(fixture.Recovered).IsEmpty();
  }

  [Test]
  public async Task DisposeAsync_AfterStart_StopsTheLoopAsync() {
    var fixture = new WatchdogFixture();
    fixture.Broker("topic-a", "sub-a").Add(100);
    fixture.Watchdog.Track("topic-a", "sub-a");
    fixture.Watchdog.Start();

    await fixture.Watchdog.DisposeAsync();
    fixture.Time.Advance(_threshold + _interval + _interval);

    await Assert.That(fixture.BacklogProbeCalls).IsEqualTo(0)
      .Because("after DisposeAsync completes the loop has exited — later clock movement must not produce sweeps");
  }

  [Test]
  public async Task DisposeAsync_CalledTwice_IsIdempotentAsync() {
    var fixture = new WatchdogFixture();
    fixture.Watchdog.Start();

    await fixture.Watchdog.DisposeAsync();
    await fixture.Watchdog.DisposeAsync();

    await Assert.That(fixture.Recovered).IsEmpty();
  }

  /// <summary>
  /// A watchdog over a broker the test controls: each subscription is the ordered list of the sequence numbers still on
  /// it, locked or not, as a peek reports them. The clock is the test's.
  /// </summary>
  private sealed class WatchdogFixture {
    private readonly Dictionary<(string, string), List<long>> _broker = [];

    public WatchdogFixture(TimeSpan? silenceThreshold = null, TimeSpan? confirmation = null, TimeSpan? busyCheckInterval = null,
        int slots = 2, TimeSpan? maxRecoveryDelay = null, TimeSpan? recoverySpread = null, double recoveryDraw = 0) {
      Slots = new ReceiveSlotTracker(slots, confirmation ?? _confirmation, Time);
      Watchdog = new ReceiveLivenessWatchdog(
        new AzureServiceBusOptions {
          ReceiveLivenessSilenceThreshold = silenceThreshold ?? _threshold,
          ReceiveLivenessProbeInterval = _interval,
          ReceiveLivenessStallConfirmation = confirmation ?? _confirmation,
          ReceiveLivenessBusyCheckInterval = busyCheckInterval ?? _busyCheck,
          ReceiveLivenessMaxRecoveryDelay = maxRecoveryDelay ?? TimeSpan.FromHours(1),
          ReceiveLivenessRecoverySpread = recoverySpread ?? TimeSpan.Zero
        },
        (topic, subscription, _) => {
          BacklogProbeCalls++;
          return topic == FailingTopic
            ? Task.FromException<long>(new InvalidOperationException("admin plane unavailable"))
            : Task.FromResult(CountOverride ?? Broker(topic, subscription).Count);
        },
        (topic, subscription, from, _) => {
          PeekedFrom.Add(from);
          OnPeek?.Invoke();
          return Task.FromResult(Broker(topic, subscription).Where(n => n >= (from ?? 0)).Cast<long?>().FirstOrDefault());
        },
        (topic, subscription, _) => {
          Recovered.Add($"{topic}/{subscription}");
          RecoveredAtMinute.Add((int)(Time.GetUtcNow() - Time.Start).TotalMinutes);
          OnRecover?.Invoke();
          return Task.CompletedTask;
        },
        Time,
        Logger,
        recoveryDraw);
    }

    public FakeTimeProvider Time { get; } = new();
    public RecordingTransportLogger Logger { get; } = new();
    public ReceiveLivenessWatchdog Watchdog { get; }
    public int BacklogProbeCalls { get; private set; }
    public List<long?> PeekedFrom { get; } = [];
    public List<string> Recovered { get; } = [];

    /// <summary>The minute, from the fixture's start, each recovery ran at.</summary>
    public List<int> RecoveredAtMinute { get; } = [];

    /// <summary>The receive slots of this instance, for a subscription tracked with them.</summary>
    public ReceiveSlotTracker Slots { get; }

    /// <summary>A minute-by-minute run of a subscription that receives another message every minute.</summary>
    public async Task RunMinutesAsync(int minutes, Action<int>? eachMinute = null) {
      for (var i = 0; i < minutes; i++) {
        Time.Advance(_interval);
        eachMinute?.Invoke((int)(Time.GetUtcNow() - Time.Start).TotalMinutes);
        Watchdog.RecordActivity("topic-a", "sub-a", 1_000_000);
        await Watchdog.ProbeAsync();
      }
    }
    public long? CountOverride { get; init; }
    public string? FailingTopic { get; set; }
    public Action? OnPeek { get; set; }
    public Action? OnRecover { get; set; }

    /// <summary>
    /// One interval on a subscription that keeps receiving: a message (<paramref name="received"/>) arrives, this
    /// instance receives it and settles it, and the sweep that ends the interval runs.
    /// </summary>
    public async Task ReceiveThenSweepAsync(string topic, string subscription, long received) {
      Time.Advance(_interval);
      Watchdog.RecordActivity(topic, subscription, received);
      await Watchdog.ProbeAsync();
    }

    public List<long> Broker(string topic, string subscription) {
      if (!_broker.TryGetValue((topic, subscription), out var waiting)) {
        waiting = [];
        _broker[(topic, subscription)] = waiting;
      }
      return waiting;
    }
  }
}
