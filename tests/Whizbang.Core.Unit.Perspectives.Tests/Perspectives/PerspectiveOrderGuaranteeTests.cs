// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2788: a perspective's order guarantee. <see cref="PerspectiveOrderGuarantee.RepairsAfter"/> is the default and costs
/// nothing; <see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/> fences each row write by the cursor generation the
/// worker read, carried by the fence in scope while the pair applies and stamped on every write prepared for its row.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public class PerspectiveOrderGuaranteeTests {
  [Test]
  public async Task WorkerOptions_DefaultToRepairsAfterAsync() {
    await Assert.That(new PerspectiveWorkerOptions().OrderGuarantee).IsEqualTo(PerspectiveOrderGuarantee.RepairsAfter);
  }

  [Test]
  public async Task ADeclaredGuarantee_OverridesTheServices_AndAnUndeclaredPerspectiveTakesItAsync() {
    var strict = "Tests.StrictOrder." + Guid.NewGuid().ToString("N");
    var relaxed = "Tests.RelaxedOrder." + Guid.NewGuid().ToString("N");
    var undeclared = "Tests.UndeclaredOrder." + Guid.NewGuid().ToString("N");
    PerspectiveOrderGuarantees.Register(strict, PerspectiveOrderGuarantee.NeverShowsStaleOrder);
    PerspectiveOrderGuarantees.Register(relaxed, PerspectiveOrderGuarantee.RepairsAfter);

    await Assert.That(PerspectiveOrderGuarantees.NeverShowsStaleOrder(strict, PerspectiveOrderGuarantee.RepairsAfter)).IsTrue();
    await Assert.That(PerspectiveOrderGuarantees.NeverShowsStaleOrder(relaxed, PerspectiveOrderGuarantee.NeverShowsStaleOrder)).IsFalse()
      .Because("a perspective that declares RepairsAfter keeps it under a strict service");
    await Assert.That(PerspectiveOrderGuarantees.NeverShowsStaleOrder(undeclared, PerspectiveOrderGuarantee.NeverShowsStaleOrder)).IsTrue();
    await Assert.That(PerspectiveOrderGuarantees.NeverShowsStaleOrder(undeclared, PerspectiveOrderGuarantee.RepairsAfter)).IsFalse();
    await Assert.That(() => PerspectiveOrderGuarantees.Register(" ", PerspectiveOrderGuarantee.RepairsAfter)).Throws<ArgumentException>();
  }

  [Test]
  public async Task TheFenceInScope_IsForItsStreamOnly_AndItsScopeRestoresTheOneBeforeAsync() {
    var (stream, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var outer = new PerspectiveCursorFence(stream, "P", 3);
    var inner = new PerspectiveCursorFence(other, "P", 4);

    await Assert.That(PerspectiveCursorFences.Current).IsNull();
    using (PerspectiveCursorFences.Enter(outer)) {
      await Assert.That(PerspectiveCursorFences.Current).IsEqualTo(outer);
      await Assert.That(PerspectiveCursorFences.For(stream)).IsEqualTo(outer);
      await Assert.That(PerspectiveCursorFences.For(other)).IsNull().Because("a fan-out write of another stream's row is not fenced");
      using (PerspectiveCursorFences.Enter(inner)) {
        await Assert.That(PerspectiveCursorFences.For(other)).IsEqualTo(inner);
      }
      await Assert.That(PerspectiveCursorFences.Current).IsEqualTo(outer);
      using (PerspectiveCursorFences.Enter(null)) {
        await Assert.That(PerspectiveCursorFences.Current).IsNull().Because("a pair that is not strict puts no fence in scope");
      }
    }
    await Assert.That(PerspectiveCursorFences.Current).IsNull();
  }

  [Test]
  public async Task AWritePreparedInScope_CarriesTheFenceForItsRow_AndKeepsItThroughTheSinkAndAMergeAsync() {
    var (stream, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var fence = new PerspectiveCursorFence(stream, "P", 7);
    PendingPerspectiveWrite write, purge, foreign, unfenced;
    using (PerspectiveCursorFences.Enter(fence)) {
      write = PendingPerspectiveWrite.Write("t", stream, PerspectiveRowVersion.Unchecked, _row());
      purge = PendingPerspectiveWrite.Purge("t", stream);
      foreign = PendingPerspectiveWrite.Write("t", other, PerspectiveRowVersion.Unchecked, _row());
    }
    unfenced = PendingPerspectiveWrite.Write("t", stream, PerspectiveRowVersion.Unchecked, _row());

    await Assert.That(write.CursorFence).IsEqualTo(fence);
    await Assert.That(purge.CursorFence).IsEqualTo(fence);
    await Assert.That(foreign.CursorFence).IsNull();
    await Assert.That(unfenced.CursorFence).IsNull().Because("a write prepared with no fence in scope carries none");
    await Assert.That(write.ForSink(new object()).CursorFence).IsEqualTo(fence);
    await Assert.That(unfenced.FollowedBy(write).CursorFence).IsEqualTo(fence).Because("the later write's fence is the one that applies");
    await Assert.That(write.FollowedBy(unfenced).CursorFence).IsEqualTo(fence).Because("a later write with no fence keeps the earlier one's");
  }

  [Test]
  public async Task TheCursorMovedException_NamesTheStreamAndThePerspectiveAsync() {
    var stream = Guid.CreateVersion7();
    var ex = new PerspectiveCursorMovedException(stream, "P");

    await Assert.That(ex.StreamId).IsEqualTo(stream);
    await Assert.That(ex.PerspectiveName).IsEqualTo("P");
    await Assert.That(ex.Message).Contains(stream.ToString());
    await Assert.That(new PerspectiveCursorMovedException().StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(new PerspectiveCursorMovedException("m").PerspectiveName).IsEqualTo(string.Empty);
    await Assert.That(new PerspectiveCursorMovedException("m", new InvalidOperationException()).InnerException).IsNotNull();
  }

  private static PerspectiveRowValues _row() =>
    new("{}", "{}", "{}", false, false, DateTime.UnixEpoch, DateTime.UnixEpoch, false, true, null, []);
  [Test]
  public async Task TheAttribute_CarriesTheGuaranteeItDeclaresAsync() {
    await Assert.That(new PerspectiveOrderGuaranteeAttribute(PerspectiveOrderGuarantee.NeverShowsStaleOrder).Guarantee)
      .IsEqualTo(PerspectiveOrderGuarantee.NeverShowsStaleOrder);
  }

  [Test]
  public async Task TheNullRebuildHolds_AreNotConfigured_AndRefuseEveryCallAsync() {
    var holds = NullPerspectiveRebuildHolds.Instance;

    await Assert.That(holds.IsConfigured).IsFalse();
    await Assert.ThrowsAsync<InvalidOperationException>(
      () => holds.TakeAsync("P", [Guid.CreateVersion7()], Guid.CreateVersion7(), TimeSpan.FromMinutes(1)));
    await Assert.ThrowsAsync<InvalidOperationException>(() => holds.CompleteAsync([], Guid.CreateVersion7()));
    await Assert.ThrowsAsync<InvalidOperationException>(() => holds.ReleaseAsync("P", [], Guid.CreateVersion7()));
  }
}
