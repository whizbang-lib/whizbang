// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// What the claim loop asks the store for, and when it lets go. Acquisition is bounded in rows (#714),
/// the outstanding budget reads inbox rows only and perspective acquisition has its own cap (#719),
/// stealing from other residues is a last resort (#725), and a sustained re-offer with idle consumers
/// releases the leases that were never started (#724).
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
[NotInParallel(Order = 102)]
public class ClaimWorkerAcquisitionBoundsTests {

  // ---- #2958 (D5): the drain stores what it fetches ------------------------------------------------

  [Test]
  public async Task Claim_SaysItsDrainStoresWhatItFetches_SoTheClaimRunsNoStorePassAsync() {
    // The inbox drain fetches through FetchInboxBatchStoredAsync, which stores the held, unstored events of the streams it
    // fetches (1142); the claim's own store pass is then redundant, and the claim must hand the drain the unstored events.
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].DrainStores).IsTrue()
      .Because("the claim loop's drain stores what it fetches, so its claims say so (p_drain_stores)");
  }

  [Test]
  public async Task Claim_CarriesTheConfiguredMinimumWorkShareAsync() {
    // #3007: the share of the acquisition's bound that fresh and re-taken rows each get while both have rows is the
    // host's to configure, and the claim carries it to the store (p_minimum_share).
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      AdaptiveOutstandingBudget = false,
      MinimumWorkShare = 0.4,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MinimumWorkShare).IsEqualTo(0.4);
  }

  // ---- #714: acquisition is bounded in rows -----------------------------------------------------

  [Test]
  public async Task Claim_CarriesARowBoundScaledFromTheStreamWindowAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxStreamsPerBatch = 1000,
      MinStreamsPerBatch = 25,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    // The window starts at its floor and the rows-per-stream estimate starts at one, so the very
    // first claim may acquire exactly floor rows: a bound in ROWS, distinct from the stream count.
    await Assert.That(coord.Requests[0].MaxAcquireRows).IsEqualTo(25)
      .Because("the stream count doubled as the row cap in the store, which made a fat stream one row per cycle; "
             + "acquisition needs its own bound in rows");
  }

  [Test]
  public async Task Claim_RowBound_NeverExceedsTheOutstandingCeilingAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxStreamsPerBatch = 1000,
      MinStreamsPerBatch = 1000,
      MaxOutstandingInboxRows = 300,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxAcquireRows).IsEqualTo(300)
      .Because("a wide stream window must not lease more rows than the drain is allowed to hold");
  }

  // ---- #719: the budget reads inbox rows only; perspective has its own cap ------------------------

  [Test]
  public async Task Budget_ReadsInboxRowsOnly_SoAPerspectiveBacklogCannotCloseInboxHeadroomAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch()) {
      // Nothing held in the inbox, a mountain held in perspectives.
      OutstandingToReport = new OutstandingWork { InboxRows = 0, OutboxRows = 0, PerspectiveRows = 50_000 },
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxStreamsPerBatch = 1000,
      MinStreamsPerBatch = 25,
      MinOutstandingInboxRows = 100,
      MaxOutstandingInboxRows = 10_000,
    }, completionMeter: new WorkCompletionMeter());

    await coord.WaitForCallsAsync(2, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[1].IncludeOutstanding).IsTrue()
      .Because("the budget is on by default and asks the store for the counts on the claim's own round trip");
    await Assert.That(coord.Requests[1].MaxAcquireRows).IsEqualTo(100)
      .Because("the budget is sized in inbox rows, so its headroom is read against inbox rows; folding perspective rows "
             + "in let a perspective backlog starve the inbox behind work it could not affect");
  }

  [Test]
  public async Task Claim_PausesPerspectiveAcquisitionWhileTheDrainBacklogIsAboveItsCapAsync() {
    var drain = new PerspectiveDrainChannel();
    for (var i = 0; i < 5; i++) {
      drain.TryWrite(TrackedGuid.New().Value);
    }
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxPerspectiveDrainBacklog = 3,
    }, perspectiveDrainChannel: drain);

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxPerspectiveStreams).IsEqualTo(0)
      .Because("with more stream ids queued than the cap, leasing more perspective work only grows the queue "
             + "ahead of a fixed-parallelism drain; held work is still re-emitted so the drain keeps moving");
  }

  [Test]
  public async Task Claim_LeavesPerspectiveAcquisitionAloneWhileTheDrainBacklogIsUnderItsCapAsync() {
    var drain = new PerspectiveDrainChannel();
    drain.TryWrite(TrackedGuid.New().Value);
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxPerspectiveDrainBacklog = 3,
    }, perspectiveDrainChannel: drain);

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxPerspectiveStreams).IsNull()
      .Because("under the cap the store's own stream bound applies; null means 'no separate perspective bound'");
  }

  [Test]
  public async Task Claim_IgnoresTheDrainBacklogWhenTheCapIsZeroAsync() {
    var drain = new PerspectiveDrainChannel();
    for (var i = 0; i < 5; i++) {
      drain.TryWrite(TrackedGuid.New().Value);
    }
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxPerspectiveDrainBacklog = 0,
    }, perspectiveDrainChannel: drain);

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxPerspectiveStreams).IsNull()
      .Because("a cap of zero switches the backlog check off, so a queue of any depth leaves the store's own bound in charge");
  }

  // ---- #725: stealing is a last resort -------------------------------------------------------------

  [Test]
  public async Task Claim_StealsOnlyAfterTwoConsecutiveEmptyInboxClaimsAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    });

    await coord.WaitForCallsAsync(4, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].AllowSteal).IsFalse()
      .Because("the first claim is the instance's own residue; ownership stays stable under normal load");
    await Assert.That(coord.Requests[1].AllowSteal).IsFalse()
      .Because("one empty claim is not evidence of an idle residue");
    await Assert.That(coord.Requests[2].AllowSteal).IsTrue()
      .Because("after two empty own-residue claims an idle instance may take unowned work assigned to other residues");
    await Assert.That(coord.Requests[3].AllowSteal).IsTrue();
  }

  [Test]
  public async Task Claim_StopsStealingOnceOwnWorkReturnsAsync() {
    // Three empty claims, then work arrives on the (stealing) fourth claim.
    var coord = new ScriptedCoordinator(call => call == 4 ? _batchOfInboxStreams(2) : _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    });

    await coord.WaitForCallsAsync(5, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[3].AllowSteal).IsTrue();
    await Assert.That(coord.Requests[4].AllowSteal).IsFalse()
      .Because("a claim that returned inbox work resets the empty streak; stealing is never the steady state");
  }

  // ---- #724: a sustained re-offer with idle consumers releases what was never started -------------

  [Test]
  public async Task RepeatedReoffer_WithIdleConsumers_ReleasesWhatNoDrainHasStarted_OncePerStreakAsync() {
    var inbox = TrackedGuid.New().Value;
    var perspective = TrackedGuid.New().Value;
    var batch = new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [inbox],
      PerspectiveStreamIds = [perspective],
    };
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForReleaseAsync(TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));
    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(14, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleasedInboxStreams).IsEquivalentTo([inbox]);
    await Assert.That(coord.ReleasedPerspectiveStreams).IsEquivalentTo([perspective]);
    await Assert.That(coord.ReleaseCalls).IsEqualTo(1)
      .Because("one streak releases once; re-releasing on every later repeat would refund attempts the store already refunded");
    await Assert.That(coord.ReleasedInstanceId).IsEqualTo(coord.InstanceId)
      .Because("the release is the stuck instance's own act, scoped to its own leases");
  }

  [Test]
  public async Task RepeatedReoffer_ABusyPerspectiveConsumer_ReleasesOnlyTheInboxAsync() {
    var inbox = TrackedGuid.New().Value;
    var batch = new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [inbox],
      PerspectiveStreamIds = [TrackedGuid.New().Value],
    };
    var perspectiveDrain = new PerspectiveDrainChannel();
    perspectiveDrain.MarkDraining(TrackedGuid.New().Value);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 60_000,
      PollingMaxIntervalMilliseconds = 60_000,
    }, perspectiveDrainChannel: perspectiveDrain, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForReleaseAsync(TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleasedInboxStreams).IsEquivalentTo([inbox]);
    await Assert.That(coord.ReleasedPerspectiveStreams).IsEmpty()
      .Because("the perspective drain is busy, so its streams are queued behind its work, not stuck");
  }

  [Test]
  public async Task RepeatedReoffer_ARowInTheInboxWorkingSet_KeepsTheInboxConsumerBusyAsync() {
    var batch = _batchOfInboxStreams(2);
    var writer = new InboxChannelWriter();
    await writer.WriteAsync(_inboxWork());
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock, inboxChannel: writer);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(16, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(0)
      .Because("a row fetched into the working set is being dispatched; the inbox consumers are not idle");
  }

  [Test]
  public async Task RepeatedReoffer_DoesNotReleaseBeforeTheConsumersWereIdleForTheIdleTimeAsync() {
    var batch = _batchOfInboxStreams(2);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(1)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 1,
      PollingMaxIntervalMilliseconds = 1,
    }, timeProvider: clock);

    // Idle from the first repeat (claim 2); at a second a claim (plus 2 ms/claim polling), 30 s have not passed by claim 30.
    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(30, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(0)
      .Because("re-offers while a drain is in progress are normal; releasing early would hand back work that was about "
             + "to be processed");
  }

  [Test]
  public async Task ProductiveClaim_ResetsTheReleaseStreak_SoALaterStuckRunReleasesAgainAsync() {
    // A stuck run, one fresh claim, then a second stuck run on a different work set.
    var first = _batchOfInboxStreams(2);
    var second = _batchOfInboxStreams(2);
    // Ten seconds a claim: the first run releases at claim 5, the second (fresh at claim 11) at claim 15.
    const int boundary = 10;
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(call => call <= boundary ? first : second) {
      OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)),
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(boundary + 8, TimeSpan.FromSeconds(15)), TimeSpan.FromSeconds(15));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(2)
      .Because("the streak belongs to a work set; a new work set that also stalls is a new stall");
  }

  [Test]
  public async Task RepeatedReoffer_StoreWithoutTheRelease_KeepsClaimingAsync() {
    var batch = _batchOfInboxStreams(1);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) {
      ReleaseThrowsNotImplemented = true,
      OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)),
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(12, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsGreaterThanOrEqualTo(1)
      .Because("the worker asked; the store declined");
    await Assert.That(coord.Requests.Count).IsGreaterThanOrEqualTo(12)
      .Because("a store that cannot release must not stop the claim loop; the leases lapse on their own as before");
  }

  // ---- #724 restored (#2958): a release needs an idle consumer, measured in time, and never runs in map mode ----

  [Test]
  public async Task ARepeatStreak_WithNoTimePassing_ReleasesNothingAsync() {
    // Only 1 ms polling ticks advance between repeats (well under the 30 s idle threshold), so no consumer has been idle for long.
    var batch = _batchOfInboxStreams(2);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch);
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 1,
      PollingMaxIntervalMilliseconds = 1,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(16, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(0)
      .Because("fifteen re-offers in no time at all are ordinary drain latency, not a stuck instance; counting claims "
        + "released work a second after it was claimed");
  }

  [Test]
  public async Task AnIdleConsumer_PastTheIdleTime_ReleasesOnce_InLegacyModeAsync() {
    var batch = _batchOfInboxStreams(2);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForReleaseAsync(TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));
    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(12, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleasedAtCall).IsEqualTo(5)
      .Because("the consumers were idle from the first repeat (claim 2) and the release follows the claim at which that "
        + "had lasted 30 s (claim 5, ten seconds a claim), not a count of claims");
    await Assert.That(coord.ReleaseCalls).IsEqualTo(1).Because("one streak releases once");
    await Assert.That(coord.ReleasedInboxStreams).IsEquivalentTo(batch.InboxStreamIds);
  }

  [Test]
  public async Task InMapMode_ARepeatStreakWithIdleConsumers_NeverReleasesAsync() {
    var stream = TrackedGuid.New().Value;
    var batch = new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      InboxStreamIds = [stream],
      // The epoch of the stream's partition: present only when the service owns partitions by map.
      StreamEpochs = new Dictionary<Guid, long> { [stream] = 3 },
    };
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(16, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(0)
      .Because("with ownership by map only the partition's owner may take the rows, which is the releaser: a release "
        + "would hand them straight back and charge their attempt again");
  }

  [Test]
  public async Task ABusyInboxConsumer_KeepsTheStreamsItHasNotReachedAsync() {
    var batch = _batchOfInboxStreams(2);
    var inboxDrain = new FakeInboxDrainChannel();
    inboxDrain.MarkDraining(TrackedGuid.New().Value);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, inboxDrainChannel: inboxDrain, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(16, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(0)
      .Because("the inbox drain is busy with another stream, so these are queued behind it, not stuck: a release would "
        + "refund and recharge their attempts for nothing");
  }

  // ---- #714: a slow claim narrows the window; a canceled release ends the loop cleanly ------------

  [Test]
  public async Task Claim_ThatTakesFarLongerThanTheLearnedNorm_NarrowsTheWindowAsync() {
    // Clean batches grow the window; the clock advances 50 ms per claim so a norm is learned, then one
    // claim takes 5 s. The window must come back narrower even though that batch was clean.
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => _batchOfInboxRows(100)) {
      OnClaim = call => clock.Advance(call == 7 ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(50)),
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxStreamsPerBatch = 1000,
      MinStreamsPerBatch = 25,
      ClaimWindowGrowthStep = 25,
      AdaptiveOutstandingBudget = false,
    }, timeProvider: clock);

    await _driveClockUntilAsync(clock, coord.WaitForCallsAsync(9, TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));

    var before = coord.Requests[6].MaxStreams;
    var after = coord.Requests[7].MaxStreams;
    await Assert.That(before).IsGreaterThan(25).Because("precondition: clean claims grew the window off its floor");
    await Assert.That(after).IsLessThan(before)
      .Because("the claim itself took a hundred times the norm; acquisition is paying for the backlog, so the loop asks for less next time (#714)");
  }

  [Test]
  public async Task ReleaseCanceledByShutdown_EndsTheLoopWithoutTreatingItAsAFailureAsync() {
    var batch = _batchOfInboxStreams(2);
    var clock = new ArmingClock();
    var coord = new ScriptedCoordinator(_ => batch) { OnClaim = _ => clock.Advance(TimeSpan.FromSeconds(10)) };
    WorkerHarness? harness = null;
    coord.OnRelease = () => {
      harness!.Cts.Cancel();
      throw new OperationCanceledException(harness.Cts.Token);
    };
    harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
    }, timeProvider: clock);
    using var _ = harness;

    await _driveClockUntilAsync(clock, coord.WaitForReleaseAsync(TimeSpan.FromSeconds(10)), TimeSpan.FromSeconds(10));
    await harness.Worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

    await Assert.That(coord.ReleaseCalls).IsEqualTo(1);
    await Assert.That(harness.Worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue()
      .Because("a release cut short by shutdown propagates the cancellation to the loop, which exits; it is not a release failure to log and swallow");
  }

  // ---- #917: the outbox has its own row bound, leases runs, and re-claims after a full batch -------

  [Test]
  public async Task Claim_CarriesTheOutboxRowBoundAndRun_IndependentOfTheStreamWindowAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxStreamsPerBatch = 1000,
      MinStreamsPerBatch = 25,
      MaxOutboxRowsPerBatch = 500,
      OutboxRunLength = 40,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxStreams).IsEqualTo(25)
      .Because("precondition: the stream window starts at its floor");
    await Assert.That(coord.Requests[0].MaxOutboxAcquireRows).IsEqualTo(500)
      .Because("the stream window used as the outbox row cap leased one row on each of the oldest streams per "
             + "claim, so a backlog on a few long streams drained one row per stream per cycle");
    await Assert.That(coord.Requests[0].OutboxRunLength).IsEqualTo(40);
  }

  [Test]
  public async Task Claim_OutboxRowBound_NarrowsToTheHeadroomUnderItsCeilingAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch()) {
      OutstandingToReport = new OutstandingWork { InboxRows = 0, OutboxRows = 9_800, PerspectiveRows = 0 },
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxOutboxRowsPerBatch = 1000,
      MaxOutstandingOutboxRows = 10_000,
    }, completionMeter: new WorkCompletionMeter());

    await coord.WaitForCallsAsync(2, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxOutboxAcquireRows).IsEqualTo(1000)
      .Because("before anything is measured the configured batch applies");
    await Assert.That(coord.Requests[1].MaxOutboxAcquireRows).IsEqualTo(200)
      .Because("holding 9,800 of a 10,000-row ceiling leaves room for 200; this is what ends a run of immediate "
             + "re-claims when the drain falls behind");
  }

  [Test]
  public async Task Claim_OutboxRowBound_IsZeroAtTheCeilingAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch()) {
      OutstandingToReport = new OutstandingWork { InboxRows = 0, OutboxRows = 12_000, PerspectiveRows = 0 },
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxOutstandingOutboxRows = 10_000,
    }, completionMeter: new WorkCompletionMeter());

    await coord.WaitForCallsAsync(2, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[1].MaxOutboxAcquireRows).IsEqualTo(0)
      .Because("an instance over its ceiling leases nothing new and only re-offers what it holds");
  }

  [Test]
  public async Task Claim_OutboxRowBoundSwitchedOff_LeavesTheStoresPreviousBoundAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      MaxOutboxRowsPerBatch = 0,
      OutboxRunLength = 0,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].MaxOutboxAcquireRows).IsNull()
      .Because("null tells the store to bound outbox acquisition by the stream window, as it did before");
    await Assert.That(coord.Requests[0].OutboxRunLength).IsEqualTo(1)
      .Because("a run below one is one row per chosen stream");
  }

  [Test]
  public async Task Claim_CarriesTheConfiguredOutboxHeadOverfetchAsync() {
    // #2845: how many candidate heads the outbox acquisition reads per head, so a claimer that finds a stream taken by a
    // concurrent claim moves on to the next one.
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      OutboxHeadOverfetch = 5,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].OutboxHeadOverfetch).IsEqualTo(5);
  }

  /// <summary>
  /// #3426: every claim says whether the host has a transport, from its publish strategy. The strategy registered when
  /// no transport package is present reports itself unconfigured, and the claim then leases only the outbox rows the
  /// instance can deliver. A strategy over a transport claims as before.
  /// </summary>
  [Test]
  public async Task Claim_SaysWhetherTheInstanceHasATransport_FromItsPublishStrategyAsync() {
    var options = new ClaimWorkerOptions { PollingIntervalMilliseconds = 20, PollingMaxIntervalMilliseconds = 60 };
    var withNone = new ScriptedCoordinator(_ => _emptyBatch());
    var withOne = new ScriptedCoordinator(_ => _emptyBatch());
    using var transportless = _startWorker(withNone, options, publishStrategy: NullMessagePublishStrategy.Instance);
    using var transported = _startWorker(withOne, options, publishStrategy: TransportPresentPublishStrategy.Instance);

    await withNone.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));
    await withOne.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(withNone.Requests[0].HasTransport).IsFalse()
      .Because("the strategy registered when there is no transport reports itself unconfigured");
    await Assert.That(withOne.Requests[0].HasTransport).IsTrue();
  }

  /// <summary>
  /// #3426: the publish strategy is a required dependency, never an optional one that is silently absent: a worker
  /// cannot be built without the fact every claim states.
  /// </summary>
  [Test]
  public async Task Constructor_WithNoPublishStrategy_ThrowsNamingTheParameterAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    var options = new ClaimWorkerOptions { PollingIntervalMilliseconds = 20, PollingMaxIntervalMilliseconds = 60 };

    var thrown = Assert.Throws<ArgumentNullException>(() => _buildWorker(coord, options, null, null, null, null, null, publishStrategy: null!));

    await Assert.That(thrown.ParamName).IsEqualTo("publishStrategy");
  }

  [Test]
  public async Task Claim_OutboxHeadOverfetchBelowOne_IsOneAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      OutboxHeadOverfetch = 0,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].OutboxHeadOverfetch).IsEqualTo(1)
      .Because("a claim reads at least its own heads; fewer candidates than heads is no overfetch");
  }

  [Test]
  public async Task FullOutboxAcquisition_ClaimsAgainWithoutSpacingAsync() {
    // The same outbox streams every time, as a backlog on a few long streams looks claim after claim,
    // but each claim's acquisition filled its bound. Every wait is a minute long and the drain linger
    // (whose tight 500 ms cadence would otherwise stand in for the re-claim) is off: a loop that waited
    // even once could not reach its fifth claim inside the test's window.
    var stream = TrackedGuid.New().Value;
    var coord = new ScriptedCoordinator(_ => new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      OutboxStreamIds = [stream],
      OutboxAcquisitionFull = true,
    }) {
      OutstandingToReport = new OutstandingWork { InboxRows = 0, OutboxRows = 100, PerspectiveRows = 0 },
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 60_000,
      PollingMaxIntervalMilliseconds = 60_000,
      NotifyDrainLingerSeconds = 0,
    }, completionMeter: new WorkCompletionMeter());

    await coord.WaitForCallsAsync(5, TimeSpan.FromSeconds(30));

    await Assert.That(harness.Worker.ImmediateReclaimCount).IsGreaterThanOrEqualTo(4)
      .Because("a full acquisition is proof there is more work; a backlog inserted before the loop reached it rings "
             + "no further doorbells, so waiting took one bounded batch per interval");
  }

  [Test]
  public async Task FullOutboxAcquisition_WithoutMeasuredHoldings_KeepsTheCadenceAsync() {
    var stream = TrackedGuid.New().Value;
    var coord = new ScriptedCoordinator(_ => new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      OutboxStreamIds = [stream],
      OutboxAcquisitionFull = true,
    });
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(3, TimeSpan.FromSeconds(10));

    await Assert.That(harness.Worker.ImmediateReclaimCount).IsEqualTo(0)
      .Because("with nothing measuring what the instance holds, back-to-back full claims would lease the whole "
             + "backlog; the loop keeps its cadence instead");
  }

  [Test]
  public async Task ReofferOfHeldOutboxStreams_WithHoldingsMeasured_StillSpacesOutAsync() {
    // The same held streams, nothing newly acquired: a re-offer. Measured holdings must not turn it
    // into an immediate re-claim.
    var stream = TrackedGuid.New().Value;
    var coord = new ScriptedCoordinator(_ => new WorkBatch {
      InboxWork = [],
      PerspectiveWork = [],
      OutboxStreamIds = [stream],
    }) {
      OutstandingToReport = new OutstandingWork { InboxRows = 0, OutboxRows = 100, PerspectiveRows = 0 },
    };
    var claimedAt = new List<long>();
    coord.OnClaim = _ => claimedAt.Add(System.Diagnostics.Stopwatch.GetTimestamp());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 50,
      PollingMaxIntervalMilliseconds = 2_000,
      NotifyHealthyPollingIntervalMilliseconds = null,
    }, completionMeter: new WorkCompletionMeter());

    await coord.WaitForCallsAsync(3, TimeSpan.FromSeconds(10));

    await Assert.That(harness.Worker.ImmediateReclaimCount).IsEqualTo(0);
    await Assert.That(System.Diagnostics.Stopwatch.GetElapsedTime(claimedAt[1], claimedAt[2]))
      .IsGreaterThan(TimeSpan.FromMilliseconds(70))
      .Because("re-offering the same held work is idle for cadence purposes; only a full ACQUISITION re-claims at once");
  }

  // ---- harness -------------------------------------------------------------------------------------

  // ---- #1853: no new inbox rows while the working set is at its byte budget ---------------------

  [Test]
  public async Task WorkingSetFull_ClaimsLeaseNoNewInboxRows_UntilItDrainsAsync() {
    const int CLAIMS_WHILE_FULL = 4;
    var writer = new InboxChannelWriter();
    var held = _inboxWork();
    await writer.WriteAsync(held);
    // What the drain does when the budget turns rows away: no row fits until the working set is empty.
    writer.DeferInboxAcquisitionUntilHeldAtMost(0);
    var coord = new ScriptedCoordinator(_ => _emptyBatch()) {
      // The held row leaves inside the last claim made while full, so that claim was sized full and the next one cannot be.
      OnClaim = call => {
        if (call == CLAIMS_WHILE_FULL) {
          writer.RemoveInFlight(held.MessageId);
        }
      },
    };
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      AdaptiveOutstandingBudget = false,
    }, inboxChannel: writer);

    await coord.WaitForCallsAsync(CLAIMS_WHILE_FULL + 1, TimeSpan.FromSeconds(5));
    var requests = coord.Snapshot();

    // Each of these claims used to lease new rows that the drain fetched, turned away and released: a full working set
    // cost a claim, a fetch and a release on every poll, while the service was already under memory pressure.
    var whileFull = requests.Take(CLAIMS_WHILE_FULL).ToList();
    await Assert.That(whileFull.Count(r => r.AcquireInbox)).IsEqualTo(0)
      .Because("no claim leases inbox rows the drain would only hand back");
    await Assert.That(whileFull.Count(r => r.AllowSteal)).IsEqualTo(0);

    var resumed = requests[CLAIMS_WHILE_FULL];
    await Assert.That(resumed.AcquireInbox).IsTrue()
      .Because("acquisition resumes once the working set has drained to where a turned-away row fits");
    await Assert.That(resumed.AllowSteal).IsFalse()
      .Because("claims that did not look for inbox work prove nothing about this instance's own residue, so they do not "
             + "count toward the license to steal");
  }

  [Test]
  public async Task WorkingSetWithRoom_ClaimsLeaseInboxRowsAsBeforeAsync() {
    var coord = new ScriptedCoordinator(_ => _emptyBatch());
    using var harness = _startWorker(coord, new ClaimWorkerOptions {
      PollingIntervalMilliseconds = 20,
      PollingMaxIntervalMilliseconds = 60,
      AdaptiveOutstandingBudget = false,
    });

    await coord.WaitForCallsAsync(1, TimeSpan.FromSeconds(5));

    await Assert.That(coord.Requests[0].AcquireInbox).IsTrue();
  }

  private static InboxWork _inboxWork() {
    var id = TrackedGuid.New().Value;
    return new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<System.Text.Json.JsonElement> {
        MessageId = MessageId.From(id),
        Payload = System.Text.Json.JsonElement.Parse("""{"a":12345}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Contracts.Orders.OrderPlaced, Contracts",
      StreamId = TrackedGuid.New().Value,
    };
  }

  private static WorkBatch _emptyBatch() => new() { InboxWork = [], PerspectiveWork = [] };

  private static WorkBatch _batchOfInboxRows(int rows) {
    var inbox = new List<InboxWork>(rows);
    for (var i = 0; i < rows; i++) {
      inbox.Add(new InboxWork { MessageId = TrackedGuid.New().Value, MessageType = "TestEvent", Envelope = null!, Attempts = 1 });
    }
    return new WorkBatch { InboxWork = inbox, PerspectiveWork = [] };
  }

  private static WorkBatch _batchOfInboxStreams(int streams) {
    var ids = new List<Guid>(streams);
    for (var i = 0; i < streams; i++) {
      ids.Add(TrackedGuid.New().Value);
    }
    return new WorkBatch { InboxWork = [], PerspectiveWork = [], InboxStreamIds = ids };
  }

  private static async Task _driveClockUntilAsync(ArmingClock clock, Task target, TimeSpan timeout) {
    using var cts = new CancellationTokenSource(timeout);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
    var pump = Task.Run(async () => {
      while (!target.IsCompleted && !linked.Token.IsCancellationRequested) {
        var due = await clock.WaitForNextArmedAsync(linked.Token);
        clock.Advance(due);
      }
    }, linked.Token);
    try {
      await target.WaitAsync(cts.Token);
    } finally {
      await linked.CancelAsync();
      await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  private static WorkerHarness _startWorker(
      ScriptedCoordinator coord,
      ClaimWorkerOptions options,
      WorkCompletionMeter? completionMeter = null,
      IPerspectiveDrainChannel? perspectiveDrainChannel = null,
      IInboxDrainChannel? inboxDrainChannel = null,
      TimeProvider? timeProvider = null,
      IInboxChannelWriter? inboxChannel = null,
      IMessagePublishStrategy? publishStrategy = null) {
    var worker = _buildWorker(coord, options, completionMeter, perspectiveDrainChannel, inboxDrainChannel, timeProvider,
      inboxChannel, publishStrategy ?? TransportPresentPublishStrategy.Instance);
    var cts = new CancellationTokenSource();
    worker.StartAsync(cts.Token).GetAwaiter().GetResult();
    return new WorkerHarness(worker, cts);
  }

  private static ClaimWorker _buildWorker(
      ScriptedCoordinator coord,
      ClaimWorkerOptions options,
      WorkCompletionMeter? completionMeter,
      IPerspectiveDrainChannel? perspectiveDrainChannel,
      IInboxDrainChannel? inboxDrainChannel,
      TimeProvider? timeProvider,
      IInboxChannelWriter? inboxChannel,
      IMessagePublishStrategy publishStrategy) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    return new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstance(coord.InstanceId),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(options),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: inboxChannel ?? new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: perspectiveDrainChannel ?? new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: inboxDrainChannel ?? new InboxDrainChannel(),
      signalingGate: NullNotifySignalingGate.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: publishStrategy,
      completionMeter: completionMeter,
      timeProvider: timeProvider);
  }

  private sealed class WorkerHarness(ClaimWorker worker, CancellationTokenSource cts) : IDisposable {
    public ClaimWorker Worker => worker;
    public CancellationTokenSource Cts => cts;
    public void Dispose() {
      cts.Cancel();
      try { worker.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }
      cts.Dispose();
    }
  }

  private sealed class StubInstance(Guid instanceId) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = instanceId;
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  /// <summary>An inbox drain channel whose in-flight set the test controls.</summary>
  private sealed class FakeInboxDrainChannel : IInboxDrainChannel {
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();
    private readonly HashSet<Guid> _inFlight = [];
    public ChannelReader<Guid> Reader => _channel.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) => _channel.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);
    public bool IsInFlight(Guid streamId) { lock (_inFlight) { return _inFlight.Contains(streamId); } }
    public void MarkDraining(Guid streamId) { lock (_inFlight) { _inFlight.Add(streamId); } }
    public void MarkDrained(Guid streamId) { lock (_inFlight) { _inFlight.Remove(streamId); } }
    public IEnumerable<Guid> InFlightStreams { get { lock (_inFlight) { return [.. _inFlight]; } } }
  }

  /// <summary>
  /// A store that answers each claim from a script keyed by call number (1-based), records every
  /// request verbatim, and records the #724 release.
  /// </summary>
  private sealed class ScriptedCoordinator(Func<int, WorkBatch> script) : IWorkCoordinator {
    private readonly Lock _lock = new();
    private readonly Dictionary<int, TaskCompletionSource> _watchers = [];
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public List<ClaimWorkRequest> Requests { get; } = [];
    /// <summary>Runs inside each claim with the 1-based call number; a test advances a fake clock here.</summary>
    public Action<int>? OnClaim { get; set; }
    /// <summary>Runs inside each release before it is recorded; a test cancels or throws here.</summary>
    public Action? OnRelease { get; set; }
    public OutstandingWork? OutstandingToReport { get; set; }
    public bool ReleaseThrowsNotImplemented { get; set; }
    public int ReleaseCalls { get; private set; }
    /// <summary>The claim (1-based) after which the first release was made; null while none has been.</summary>
    public int? ReleasedAtCall { get; private set; }
    public Guid ReleasedInstanceId { get; private set; }
    public List<Guid> ReleasedInboxStreams { get; } = [];
    public List<Guid> ReleasedPerspectiveStreams { get; } = [];

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      WorkBatch batch;
      lock (_lock) {
        Requests.Add(request);
        var call = Requests.Count;
        OnClaim?.Invoke(call);
        batch = script(call);
        if (request.IncludeOutstanding && OutstandingToReport is not null) {
          batch = batch with { Outstanding = OutstandingToReport };
        }
        if (_watchers.TryGetValue(call, out var tcs)) { tcs.TrySetResult(); }
      }
      return Task.FromResult(batch);
    }

    public ValueTask<OutstandingWork?> CountOutstandingWorkAsync(Guid instanceId, CancellationToken cancellationToken = default)
      => ValueTask.FromResult(OutstandingToReport);

    public Task<UnstartedLeaseRelease> ReleaseUnstartedLeasesAsync(
        Guid instanceId, IReadOnlyList<Guid> inboxStreamIds, IReadOnlyList<Guid> perspectiveStreamIds,
        CancellationToken cancellationToken = default) {
      lock (_lock) {
        // The signal a test waits on is the release having been recorded (or having thrown), never its start: it was set
        // first, so a test awaiting it could read ReleasedInboxStreams before the release had added to it, and under load
        // it did (#3007's run). Set in the finally, after every write the test reads, whichever way the release ends.
        try {
          ReleaseCalls++;
          OnRelease?.Invoke();
          if (ReleaseThrowsNotImplemented) {
            throw new NotImplementedException("this store does not implement ReleaseUnstartedLeasesAsync.");
          }
          ReleasedInstanceId = instanceId;
          ReleasedAtCall ??= Requests.Count;
          ReleasedInboxStreams.AddRange(inboxStreamIds);
          ReleasedPerspectiveStreams.AddRange(perspectiveStreamIds);
        } finally {
          _released.TrySetResult();
        }
      }
      return Task.FromResult(new UnstartedLeaseRelease(inboxStreamIds.Count, perspectiveStreamIds.Count));
    }

    public Task WaitForCallsAsync(int n, TimeSpan timeout) {
      TaskCompletionSource tcs;
      lock (_lock) {
        if (Requests.Count >= n) { return Task.CompletedTask; }
        if (!_watchers.TryGetValue(n, out tcs!)) {
          tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _watchers[n] = tcs;
        }
      }
      return tcs.Task.WaitAsync(timeout);
    }

    public Task WaitForReleaseAsync(TimeSpan timeout) => _released.Task.WaitAsync(timeout);

    /// <summary>The requests so far, copied under the lock the claims are recorded under.</summary>
    public List<ClaimWorkRequest> Snapshot() {
      lock (_lock) { return [.. Requests]; }
    }

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) =>
      Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }
}
