// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3237: the removed-row driver (<see cref="RemovedRowGiveBack"/>) passes the walk its budget of rows, reports the groups the
/// walk has left, and knows nothing of them while another instance holds the walk.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/RemovedRowGiveBack.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  [Test]
  public async Task AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync() {
    await using var conn = await _openAsync();
    await _addRemovedRowNoPartExplainsAsync(conn, (Guid)TrackedGuid.New(), TYPE, epochs: 1);
    await _restartTheRemovedRowWalkAsync(conn);
    await using var holder = await _openAsync();
    await using var tx = await holder.BeginTransactionAsync();
    await _executeAsync(holder, "SELECT 1 FROM wh_settings WHERE setting_key = 'removed_row_check_cursor' FOR UPDATE");
    var logger = new StepLogger();

    var cycle = await RemovedRowGiveBack.RunAsync(conn, "\"public\"", groups: 4, checkRows: 100, logger, metrics: null, CancellationToken.None);
    await tx.RollbackAsync();

    await Assert.That(cycle.Checked).IsEqualTo(-1).Because("another instance holds the walk's cursor");
    await Assert.That(cycle.GroupsLeft).IsNull().Because("what is left is not known while another instance walks");
    await Assert.That(logger.Entries.Count(e => e.Message.StartsWith("Removed-row audit", StringComparison.Ordinal))).IsEqualTo(0);
  }

  [Test]
  public async Task TheRemovedRowDriver_RefusesABudgetBelowOneAsync() {
    await using var conn = await _openAsync();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(conn, "\"public\"", 1, 0, null, null, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(conn, "\"public\"",
        new DoubledDigestBucketRepairOptions { RemovedRowCheckMaxDuration = TimeSpan.Zero }, new FakeTimeProvider(), null, null, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(conn, "\"public\"", null!, new FakeTimeProvider(), null, null, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(
        conn, "\"public\"", new DoubledDigestBucketRepairOptions(), null!, null, null, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }
}
