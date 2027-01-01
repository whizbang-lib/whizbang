// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The decisions a rewind made again on a row, carried beside the row's write for that row only (#3028 I3).</summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
public class CollectiveRowDecisionsTests {
  [Test]
  public async Task Begin_AppliesToThatRowOnly_UntilTheHandleIsDisposed_AndRestoresAnOuterSetAsync() {
    var row = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var outer = new CollectiveRowDecisionSet("Model", "Perspective", null, [new CollectiveRowDecision(1, true, false, null, null)]);
    var inner = new CollectiveRowDecisionSet("Model", "Perspective", Guid.CreateVersion7(), [new CollectiveRowDecision(2, false, true, null, null)]);

    await Assert.That(CollectiveRowDecisions.For(row)).IsNull();
    using (CollectiveRowDecisions.Begin(row, outer)) {
      using (CollectiveRowDecisions.Begin(row, inner)) {
        await Assert.That(CollectiveRowDecisions.For(row)).IsSameReferenceAs(inner);
      }
      await Assert.That(CollectiveRowDecisions.For(row)).IsSameReferenceAs(outer);
      await Assert.That(CollectiveRowDecisions.For(other)).IsNull().Because("a set names one row; any other row is written alone");
    }
    await Assert.That(CollectiveRowDecisions.For(row)).IsNull();
  }

  [Test]
  public async Task Begin_RefusesNoSetAsync() =>
    await Assert.That(() => CollectiveRowDecisions.Begin(Guid.CreateVersion7(), null!)).Throws<ArgumentNullException>();
}
