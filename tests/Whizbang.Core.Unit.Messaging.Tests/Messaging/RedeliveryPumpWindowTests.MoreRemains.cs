// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2977: an answer that left something it was asked for behind says so on its last bundle, and only there, so the
/// receiver never gives up on a type from what the answer brought.
/// </summary>
public partial class RedeliveryPumpWindowTests {
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task CompleteWhole_SaysOnTheLastBundleOnlyWhetherTheAnswerLeftSomethingBehindAsync(bool leftSomething) {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(),
      new RedeliveryPumpOptions { MaxInnerEventsPerComposite = 1 });
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: true, TrackedGuid.New().Value);
    // Known before the answer goes on: an earlier bundle still says only that more bundles follow.
    answer.MoreRemains = leftSomething;
    _ = await answer.PublishAsync([_evt(TrackedGuid.New().Value, 1, 10), _evt(TrackedGuid.New().Value, 1, 11)], new RedeliveryAnswerWindow(9, 20));

    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(9, 20), notServedEventTypes: null);

    await Assert.That(serializer.Composites.ConvertAll(c => (c.AnswerContinues, c.AnswerMoreRemains)))
      .IsEquivalentTo([(true, false), (false, leftSomething)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task CompleteWhole_AnAnswerThatCouldCarryNothing_SaysItLeftSomethingBehindAsync() {
    var serializer = new CaptureSerializer();
    var pump = new RedeliveryPump(new CaptureTransport(), serializer, _instance(), new CompositeFactory(), new RedeliveryPumpOptions());
    var answer = pump.BeginAnswer("t", "billing", answersWholeType: true, TrackedGuid.New().Value);
    answer.MoreRemains = true;

    _ = await answer.CompleteWholeAsync(new RedeliveryAnswerWindow(9, 20), notServedEventTypes: null);

    await Assert.That(serializer.Composites.Single().AnswerMoreRemains).IsTrue();
  }

  [Test]
  public async Task AnswerMoreRemains_RoundTripsOnTheWire_AndIsFalseFromAnOlderOriginAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var info = options.GetTypeInfo(typeof(RedeliveryComposite));
    var bundle = new RedeliveryComposite { StreamId = TrackedGuid.New().Value, AnswersWindow = true, AnswerMoreRemains = true };

    var json = JsonSerializer.Serialize(bundle, info);
    var read = (IIdentityPreservingComposite)JsonSerializer.Deserialize(json, info)!;
    var older = (IIdentityPreservingComposite)JsonSerializer.Deserialize(
      json.Replace("\"AnswerMoreRemains\":true", "\"AnswerMoreRemainsUnknown\":true", StringComparison.Ordinal), info)!;

    await Assert.That(read.AnsweredWindow!.Value.MoreRemains).IsTrue();
    await Assert.That(older.AnsweredWindow!.Value.MoreRemains).IsFalse()
      .Because("an origin that predates the field says nothing of what it left, and its answer is judged as before");
  }
}
