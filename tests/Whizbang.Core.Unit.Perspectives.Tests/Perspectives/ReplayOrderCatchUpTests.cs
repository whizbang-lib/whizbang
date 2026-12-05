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
    await Assert.That(FirstOutOfPlace([])).IsNull();
    await Assert.That(FirstOutOfPlace([new StoredEvent(_id(1), Guid.Empty, 0)])).IsNull();
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(2), Guid.Empty, 0),
      new StoredEvent(_id(1), Guid.Empty, 0),
    ])).IsNull().Because("local events keep the places the stream gave them, whatever their ids");
    await Assert.That(FirstOutOfPlace([
      new StoredEvent(_id(1), _origin, 1),
      new StoredEvent(_id(9), _otherOrigin, 7),
      new StoredEvent(_id(2), _origin, 2),
      new StoredEvent(_id(8), _otherOrigin, 8),
    ])).IsNull().Because("each origin arrived in its own order; the interleaving of origins is arrival order");
  }

  [Test]
  public async Task AnOriginsEventsInArrivalOrderOtherThanItsOwn_AreOutOfPlace_FromTheFirstSlotThatDiffersAsync() {
    var trigger = FirstOutOfPlace([
      new StoredEvent(_id(1), Guid.Empty, 0),
      new StoredEvent(_id(5), _origin, 2),
      new StoredEvent(_id(9), _otherOrigin, 1),
      new StoredEvent(_id(4), _origin, 1),
    ]);

    await Assert.That(trigger).IsEqualTo(_id(5))
      .Because("the origin committed the version-4 event first; the event applied in its place is where the replay differs");
  }

  [Test]
  public async Task AnEventWithoutAPosition_IsPlacedByItsId_AmongItsOriginsEventsAsync() {
    var trigger = FirstOutOfPlace([
      new StoredEvent(_id(7), _origin, 3),
      new StoredEvent(_id(2), _origin, 0),
    ]);

    await Assert.That(trigger).IsEqualTo(_id(7))
      .Because("a redelivery that lost its position goes before the first positioned event whose id sorts after its own");
  }
}
