// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// <see cref="PerspectiveRunnerBase{TPerspective, TModel}.DecideCollectivesAgainAsync"/> (#3028 addendum A.6, D5): a replay
/// from the stream's start that decides again what the collective applier asks, writes nothing, and says whether the row
/// it ends with differs from the stored one; a row whose history cannot be replayed is frozen (null).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
public class RunnerBaseDecideAgainTests {
  [Test]
  public async Task AModelWithNoCollectives_HasNothingToDecideAgainAsync() {
    var harness = new RbHarness();
    harness.Add(harness.Marked("a"));

    var decided = await harness.Runner.DecideCollectivesAgainAsync(harness.StreamId, RbHarness.NAME);

    await Assert.That(decided).IsSameReferenceAs(CollectiveRowRedecision.Unchanged);
  }

  [Test]
  public async Task AnEphemeralPerspective_IsFrozen_ItsBodiesAreReapedAsync() {
    var harness = new RbHarness { Collectives = new RbApplier(), Traits = new RbTraits { IsEphemeral = true } };

    await Assert.That(await harness.Runner.DecideCollectivesAgainAsync(harness.StreamId, RbHarness.NAME)).IsNull();
  }

  [Test]
  public async Task TheDecisionsTheApplierAsksFor_AreReturned_AndNothingIsWrittenAsync() {
    var applier = new RedecidingApplier();
    var harness = new RbHarness { Collectives = applier };
    var marked = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, marked.MessageId.Value);

    var decided = await harness.Runner.DecideCollectivesAgainAsync(harness.StreamId, RbHarness.NAME);

    await Assert.That(decided!.Decisions).Count().IsEqualTo(1);
    await Assert.That(decided.Decisions[0]).IsEqualTo(
      new CollectiveRowDecision(7, Reached: true, WasReached: false, marked.MessageId.Value, marked.LocalCommitSequence));
    await Assert.That(decided.RowDiffers).IsTrue().Because("the decision folds a mark the stored row lacks");
    await Assert.That(applier.SawRowDeleted).IsFalse();
    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
  }

  [Test]
  public async Task ARowAsStored_DoesNotDiffer_AndNoRowOnEitherSide_DoesNotDifferAsync() {
    var same = new RbHarness { Collectives = new RbApplier() };
    var marked = same.Add(same.Marked("a"));
    same.Rows.Seed(same.StreamId, new RbModel { Id = same.StreamId, Marks = "a" }, marked.MessageId.Value);
    var empty = new RbHarness { Collectives = new RbApplier() };
    var orphan = new RbHarness { Collectives = new RbApplier() };
    orphan.Rows.Seed(orphan.StreamId, new RbModel { Id = orphan.StreamId, Marks = "a" });
    var unstored = new RbHarness { Collectives = new RbApplier() };
    unstored.Add(unstored.Marked("a"));

    await Assert.That((await same.Runner.DecideCollectivesAgainAsync(same.StreamId, RbHarness.NAME))!.RowDiffers).IsFalse();
    await Assert.That((await empty.Runner.DecideCollectivesAgainAsync(empty.StreamId, RbHarness.NAME))!.RowDiffers).IsFalse();
    await Assert.That((await unstored.Runner.DecideCollectivesAgainAsync(unstored.StreamId, RbHarness.NAME))!.RowDiffers).IsTrue()
      .Because("the replay makes a row the store does not hold");
    await Assert.That((await orphan.Runner.DecideCollectivesAgainAsync(orphan.StreamId, RbHarness.NAME))!.RowDiffers).IsTrue()
      .Because("the store holds a row no event of the stream makes");
    await Assert.That(async () => await same.Runner.DecideCollectivesAgainAsync(same.StreamId, " ")).Throws<ArgumentException>();
  }

  /// <summary>Adds one apply decided again after the stream's first event, and decides it reached, folding a mark.</summary>
  private sealed class RedecidingApplier : ICollectiveReplayApplier {
    private bool _served;

    public bool SawRowDeleted { get; private set; }

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CancellationToken cancellationToken) {
      if (_served || streamEvents.Count == 0) {
        return Task.FromResult(streamEvents);
      }
      _served = true;
      var anchor = streamEvents[0];
      var decided = Rb.Envelope(new RedecidedCollectiveEvent(
        new RbCollective(), "entry", 7, anchor.MessageId.Value, anchor.LocalCommitSequence, wasReached: false));
      return Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>([anchor, decided, .. streamEvents.Skip(1)]);
    }

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) {
      var redecided = (RedecidedCollectiveEvent)collectiveEvent;
      SawRowDeleted |= redecided.RowDeleted;
      redecided.Reached = true;
      return (RbModel)currentModel with { Marks = ((RbModel)currentModel).Marks + "+" };
    }

    public IReadOnlyList<string> CollectiveEventTypeNamesFor(string modelTypeName) => ["RbCollective"];
  }
}
