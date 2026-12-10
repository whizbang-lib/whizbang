// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using static Whizbang.Core.Perspectives.ReplayOrderCatchUp;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2810 (transitional): the first event a cursor applied in a place other than the replay's. The live apply folds a
/// stream in stream order; a replay deals each origin's events into that origin's places in the origin's order.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/ReplayOrderCatchUp.cs</code-under-test>
[Category("Unit")]
public class ReplayOrderCatchUpTests {
  private static readonly Guid _origin = Guid.Parse("10000000-0000-0000-0000-000000000000");
  private static readonly Guid _otherOrigin = Guid.Parse("20000000-0000-0000-0000-000000000000");

  private static Guid _id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

  [Test]
  public async Task Streams_InReplayOrder_HaveNothingOutOfPlaceAsync() {
    await Assert.That(FirstOutOfPlace([], StreamOrderRule.SequenceFirst)).IsNull();
    await Assert.That(FirstOutOfPlace([new StoredEvent(_id(1), Guid.Empty, 0)], StreamOrderRule.SequenceFirst)).IsNull();
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(2), Guid.Empty, 0),
      new StoredEvent(_id(1), Guid.Empty, 0),
    ], StreamOrderRule.SequenceFirst)).IsNull().Because("local events keep the places the stream gave them, whatever their ids");
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(1), _origin, 1),
      new StoredEvent(_id(9), _otherOrigin, 7),
      new StoredEvent(_id(2), _origin, 2),
      new StoredEvent(_id(8), _otherOrigin, 8),
    ], StreamOrderRule.SequenceFirst)).IsNull().Because("each origin arrived in its own order; the interleaving of origins is arrival order");
  }

  [Test]
  public async Task AnOriginsEventsInArrivalOrderOtherThanItsOwn_AreOutOfPlace_FromTheFirstSlotThatDiffersAsync() {
    var trigger = FirstOutOfPlace([
      new StoredEvent(_id(1), Guid.Empty, 0),
      new StoredEvent(_id(5), _origin, 2),
      new StoredEvent(_id(9), _otherOrigin, 1),
      new StoredEvent(_id(4), _origin, 1),
    ], StreamOrderRule.SequenceFirst);

    await Assert.That(trigger).IsEqualTo(_id(5))
      .Because("the origin committed the version-4 event first; the event applied in its place is where the replay differs");
  }

  [Test]
  public async Task AnEventWithoutAPosition_IsPlacedByItsId_AmongItsOriginsEventsAsync() {
    var trigger = FirstOutOfPlace([
      new StoredEvent(_id(7), _origin, 3),
      new StoredEvent(_id(2), _origin, 0),
    ], StreamOrderRule.SequenceFirst);

    await Assert.That(trigger).IsEqualTo(_id(7))
      .Because("a redelivery that lost its position goes before the first positioned event whose id sorts after its own");
  }

  [Test]
  public async Task EventsPublishedBeforeTheirStamp_ArePlacedByTheirOriginStreamVersion_NotByIdAsync() {
    // Merging #2810 with #2800: the replay places an event without a commit sequence by its origin stream version, so a
    // cascade whose derived ids sort against its versions is in replay order when stored in version order.
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(9), _origin, 0, 1),
      new StoredEvent(_id(2), _origin, 0, 2),
      new StoredEvent(_id(5), _origin, 0, 3),
    ], StreamOrderRule.SequenceFirst)).IsNull().Because("the replay deals the origin's events by version, so a stream stored by version needs no rewind");

    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(2), _origin, 0, 2),
      new StoredEvent(_id(9), _origin, 0, 1),
    ], StreamOrderRule.SequenceFirst)).IsEqualTo(_id(2)).Because("the origin wrote version 1 first; the event applied in its place is where the replay differs");
  }

  [Test]
  public async Task AnEventFromAnOriginBeforeVersions_IsPlacedAsTheReplayPlacesIt_ByIdAsync() {
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(7), _origin, 0, null),
      new StoredEvent(_id(2), _origin, 0, null),
    ], StreamOrderRule.SequenceFirst)).IsEqualTo(_id(7)).Because("without a sequence or a version, the id is the only order the replay has");
  }
}
