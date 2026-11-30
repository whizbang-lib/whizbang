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
/// #2703: an origin always ends its answer with a bundle the requester hears. An answer that carried nothing ends with
/// one empty bundle, and the last bundle names the requested types the origin does not serve, so the requester can let
/// go of what no answer will ever bring.
/// </summary>
public partial class RedeliveryPumpWindowTests {
  [Test]
  public async Task CompleteWhole_AnAnswerThatCarriedNothing_PublishesOneEmptyLastBundleAsync() {
    var transport = new CaptureTransport();
    var serializer = new CaptureSerializer();
    var origin = TrackedGuid.New().Value;
    var pump = new RedeliveryPump(transport, serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());
    var answer = pump.BeginAnswer("inbox.whizbang.service.billing", "billing", answersWholeType: true, origin);

    var published = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(9, 20), ["Contracts.Sagas.StepTaken, Contracts"]);

    await Assert.That(published).IsEqualTo(1);
    var bundle = serializer.Composites.Single();
    await Assert.That(bundle.InnerEventIds).IsEmpty();
    await Assert.That(bundle.InnerPayloads).IsEmpty();
    await Assert.That(bundle.InnerTypeNames).IsEmpty();
    await Assert.That(bundle.OriginServiceId).IsEqualTo(origin);
    await Assert.That(bundle.NotServedEventTypes).IsEquivalentTo(["Contracts.Sagas.StepTaken, Contracts"])
      .Because("the requester learns which of the types it asked for this origin will never serve");
    await Assert.That((bundle.AnswerContinues, bundle.AnswerBundleIndex, bundle.AnswerBundleCount, bundle.AnswersWholeType))
      .IsEqualTo((false, 0, (int?)1, true)).Because("the empty bundle is the whole answer");
    await Assert.That((bundle.AnswersWindow, bundle.AnsweredFromCommitSequence, bundle.AnsweredToCommitSequence))
      .IsEqualTo((true, (long?)9, (long?)20));
    var session = RedeliveryPump.AnswerSessionFor(origin, "inbox.whizbang.service.billing", "billing", scope: null);
    await Assert.That(bundle.StreamId).IsEqualTo(session).Because("with no stream of its own, the bundle rides the answer's session");
    await Assert.That(transport.Published.Single().Destination.Metadata!["StreamId"].GetString()).IsEqualTo(session.ToString());
  }

  [Test]
  public async Task CompleteWhole_OnABackfillsPump_RidesTheBackfillsStreamAsync() {
    var serializer = new CaptureSerializer();
    var backfill = TrackedGuid.New().Value;
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions()) {
      BundleStreamId = backfill,
    };
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: false, TrackedGuid.New().Value, stateOnly: true);

    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(null, null), notServedEventTypes: []);

    var bundle = serializer.Composites.Single();
    await Assert.That(bundle.StreamId).IsEqualTo(backfill);
    await Assert.That(bundle.NotServedEventTypes).IsNull().Because("an empty list names nothing, and stays off the wire");
    await Assert.That(bundle.AnswersWholeType).IsFalse();
  }

  [Test]
  public async Task CompleteWhole_AfterBundles_NamesTheTypesNotServedOnTheLastBundleOnlyAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(),
      new RedeliveryPumpOptions { MaxInnerEventsPerComposite = 1 });
    var (a, b) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: true, TrackedGuid.New().Value);
    _ = await answer.PublishAsync([_evt(a, 1, 10), _evt(b, 1, 11)], new RedeliveryAnswerWindow(9, 20));

    var completed = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(0, 99), ["Contracts.Sagas.StepTaken, Contracts"]);
    var completedAgain = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(0, 99), ["Contracts.Sagas.StepTaken, Contracts"]);

    await Assert.That((completed, completedAgain)).IsEqualTo((1, 0)).Because("an answer ends once");
    await Assert.That(serializer.Composites.Count).IsEqualTo(2).Because("no empty bundle follows an answer that carried events");
    await Assert.That(serializer.Composites[0].NotServedEventTypes).IsNull();
    var last = serializer.Composites[1];
    await Assert.That(last.InnerStreamIds).IsEquivalentTo([b]);
    await Assert.That(last.NotServedEventTypes).IsEquivalentTo(["Contracts.Sagas.StepTaken, Contracts"]);
    await Assert.That((last.AnswerContinues, last.AnswerBundleCount)).IsEqualTo((false, (int?)2));
    await Assert.That((last.AnsweredFromCommitSequence, last.AnsweredToCommitSequence)).IsEqualTo(((long?)9, (long?)20))
      .Because("the held bundle keeps the window it was published for");
  }

  [Test]
  public async Task CompleteWhole_AfterComplete_PublishesNothingMoreAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: true, TrackedGuid.New().Value);
    _ = await answer.PublishAsync([_evt(TrackedGuid.New().Value, 1, 10)], new RedeliveryAnswerWindow(9, 20));
    _ = await answer.CompleteAsync();

    var completed = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(9, 20), null);

    await Assert.That(completed).IsEqualTo(0).Because("the answer already ended with its last bundle");
    await Assert.That(serializer.Composites.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Complete_AfterCompleteWhole_PublishesNothingMoreAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: true, TrackedGuid.New().Value);
    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(9, 20), null);

    var completed = await answer.CompleteAsync();

    await Assert.That(completed).IsEqualTo(0);
    await Assert.That(serializer.Composites.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Publish_ThatAnswersNoRequest_NamesNoTypeNotServedAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());

    _ = await pump.PublishAsync([_evt(TrackedGuid.New().Value, 1, 10)], topic: "t", target: "billing");

    await Assert.That(serializer.Composites.Single().NotServedEventTypes).IsNull();
  }
}
