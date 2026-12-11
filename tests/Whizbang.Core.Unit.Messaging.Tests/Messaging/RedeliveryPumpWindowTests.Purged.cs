// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3052: an answer's last bundle names the requested streams the origin purged, whether the answer carried nothing (its
/// one empty bundle) or carried events of other streams (the held-back last bundle); an empty list stays off the wire.
/// </summary>
public partial class RedeliveryPumpWindowTests {
  [Test]
  public async Task CompleteWhole_AnAnswerThatCarriedNothing_NamesThePurgedStreamsOnItsEmptyBundleAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: false, TrackedGuid.New().Value);
    var purged = TrackedGuid.New().Value;

    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(130, 140), notServedEventTypes: null, purgedStreamIds: [purged]);

    var bundle = serializer.Composites.Single();
    await Assert.That(bundle.PurgedStreamIds).IsEquivalentTo([purged])
      .Because("the requester learns that no answer from this origin will bring that stream's events");
    await Assert.That(bundle.NotServedEventTypes).IsNull();
  }

  [Test]
  public async Task CompleteWhole_AfterBundles_NamesThePurgedStreamsOnTheLastBundleOnly_AndAnEmptyListNoneAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(),
      new RedeliveryPumpOptions { MaxInnerEventsPerComposite = 1 });
    var (a, b, purged) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: false, TrackedGuid.New().Value);
    _ = await answer.PublishAsync([_evt(a, 1, 10), _evt(b, 1, 11)], new RedeliveryAnswerWindow(9, 20));

    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(0, 99), null, [purged]);
    var other = pump.BeginAnswer("t", "billing", answersWholeType: false, TrackedGuid.New().Value);
    _ = await other.CompleteWholeAsync(new RedeliveryAnswerWindow(0, 99), null, purgedStreamIds: []);

    await Assert.That(serializer.Composites[0].PurgedStreamIds).IsNull();
    await Assert.That(serializer.Composites[1].PurgedStreamIds).IsEquivalentTo([purged]);
    await Assert.That(serializer.Composites[2].PurgedStreamIds).IsNull().Because("an empty list names nothing, and stays off the wire");
  }
}
