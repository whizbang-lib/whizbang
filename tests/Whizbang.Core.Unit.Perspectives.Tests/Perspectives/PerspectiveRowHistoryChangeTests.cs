// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The perspective a replay write consults for its row's change point, carried for that row only (#3028 I3).</summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
public class PerspectiveRowHistoryChangeTests {
  [Test]
  public async Task Begin_AppliesToThatRowOnly_UntilTheHandleIsDisposed_AndRestoresAnOuterOneAsync() {
    var row = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();

    await Assert.That(PerspectiveRowHistoryChange.For(row)).IsNull();
    using (PerspectiveRowHistoryChange.Begin(row, "Outer")) {
      using (PerspectiveRowHistoryChange.Begin(row, "Inner")) {
        await Assert.That(PerspectiveRowHistoryChange.For(row)).IsEqualTo("Inner");
      }
      await Assert.That(PerspectiveRowHistoryChange.For(row)).IsEqualTo("Outer");
      await Assert.That(PerspectiveRowHistoryChange.For(other)).IsNull().Because("it names one row; any other row keeps the guard");
    }
    await Assert.That(PerspectiveRowHistoryChange.For(row)).IsNull();
  }

  [Test]
  public async Task Begin_RefusesNoPerspectiveAsync() =>
    await Assert.That(() => PerspectiveRowHistoryChange.Begin(Guid.CreateVersion7(), " ")).Throws<ArgumentException>();
}
