// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.Keyed;

/// <summary>The set-based change a many-row route returns (#3013): an update with setters, or a delete.</summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/RowsChange.cs</code-under-test>
public class RowsChangeTests {
  internal sealed record Row {
    public Guid ItemId { get; init; }
    public Guid? LevelId { get; init; }
  }

  [Test]
  public async Task Update_KeepsTheWhereAndTheSettersAsync() {
    var level = Guid.NewGuid();

    var change = RowsChange.Update<Row>(r => r.LevelId == level, s => s.SetProperty(r => r.LevelId, (Guid?)null));

    await Assert.That(change.Kind).IsEqualTo(RowsChangeKind.Update);
    await Assert.That(change.Where.Compile()(new Row { LevelId = level })).IsTrue();
    await Assert.That(change.Setters).IsNotNull();
  }

  [Test]
  public async Task Delete_KeepsTheWhereAndHasNoSettersAsync() {
    var change = RowsChange.Delete<Row>(r => r.LevelId == null);

    await Assert.That(change.Kind).IsEqualTo(RowsChangeKind.Delete);
    await Assert.That(change.Where.Compile()(new Row())).IsTrue();
    await Assert.That(change.Setters).IsNull();
  }

  [Test]
  public async Task UpdateAndDelete_RefuseAMissingPartAsync() {
    await Assert.That(() => RowsChange.Update<Row>(null!, s => s.SetProperty(r => r.LevelId, (Guid?)null))).Throws<ArgumentNullException>();
    await Assert.That(() => RowsChange.Update<Row>(r => true, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RowsChange.Delete<Row>(null!)).Throws<ArgumentNullException>();
  }
}
