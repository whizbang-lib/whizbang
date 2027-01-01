// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The records a fold of one stream moves between lives (#3063): the deleted model an undelete continues from is there
/// only while the current record is deleted.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveLifeLedger.cs</code-under-test>
[Category("Unit")]
public class PerspectiveLifeLedgerTests {
  private sealed record Model(string Name);

  [Test]
  public async Task ALiveRecord_HasNoDeletedModel_ADeletedOneHasItsStateWhenDeletedAsync() {
    var model = new Model("deleted");

    var live = PerspectiveLifeLedger<Model>.Live(exists: true);
    var deleted = PerspectiveLifeLedger<Model>.Deleted(Guid.CreateVersion7(), DateTimeOffset.UnixEpoch, model);

    await Assert.That(live.IsDeleted).IsFalse();
    await Assert.That(live.DeletedModel).IsNull().Because("only a deleted record has a state an undelete continues from");
    await Assert.That(deleted.IsDeleted).IsTrue();
    await Assert.That(deleted.DeletedModel).IsSameReferenceAs(model);
  }
}
