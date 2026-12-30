// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3314: the streams a doorbell's claim passed over are owed a claim until their drain ends, and the owed claim is asked
/// for exactly once, by whichever side sees the other has happened.
/// </summary>
/// <remarks>The worker's own seams are in <c>ClaimWorkerDoorbellInFlightTests</c>; these pin the set's bookkeeping.</remarks>
/// <code-under-test>src/Whizbang.Core/Workers/StreamsOwedAClaim.cs</code-under-test>
public class StreamsOwedAClaimTests {
  [Test]
  public async Task StreamsStillInFlight_AreOwed_UntilTheirDrainEndsAsync() {
    var wakes = 0;
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    var owed = new StreamsOwedAClaim(_ => true, () => wakes++);

    owed.Owe([first, second]);

    await Assert.That(owed.Count).IsEqualTo(2).Because("both streams' drains are in flight, so both are owed a claim");
    await Assert.That(wakes).IsEqualTo(0).Because("nothing is asked for until a drain ends");

    owed.Answer(first);

    await Assert.That(owed.Count).IsEqualTo(1).Because("the ended drain's stream is no longer owed");
    await Assert.That(wakes).IsEqualTo(1).Because("the ended drain asks for the owed claim");
  }

  [Test]
  public async Task AStreamWhoseDrainAlreadyEnded_IsAnsweredAtOnce_AndOwedNothingAsync() {
    var wakes = 0;
    var owed = new StreamsOwedAClaim(_ => false, () => wakes++);

    owed.Owe([TrackedGuid.New().Value]);

    await Assert.That(owed.Count).IsEqualTo(0).Because("a drain that ended before the stream was recorded leaves nothing owed");
    await Assert.That(wakes).IsEqualTo(1).Because("the claim side answers it, since the drain's end found nothing owed");
  }

  [Test]
  public async Task NoStreamsPassedOver_OweNothingAsync() {
    var wakes = 0;
    var owed = new StreamsOwedAClaim(_ => true, () => wakes++);

    owed.Owe(null);

    await Assert.That(owed.Count).IsEqualTo(0);
    await Assert.That(wakes).IsEqualTo(0);
  }

  [Test]
  public async Task AStreamAnsweredTwice_WakesOnceAsync() {
    var wakes = 0;
    var stream = TrackedGuid.New().Value;
    var owed = new StreamsOwedAClaim(_ => true, () => wakes++);

    owed.Owe([stream]);
    owed.Answer(stream);
    owed.Answer(stream);

    await Assert.That(owed.Count).IsEqualTo(0);
    await Assert.That(wakes).IsEqualTo(1).Because("only the side that removes the stream wakes the loop");
  }
}
