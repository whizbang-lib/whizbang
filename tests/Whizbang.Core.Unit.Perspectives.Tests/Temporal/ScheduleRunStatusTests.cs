// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// The values of <see cref="ScheduleRunStatus"/> are what the database writes to <c>wh_schedule_runs.status</c>: the SQL
/// functions spell them as numbers, so a value that moved would misread every stored row.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
[Category("Unit")]
public class ScheduleRunStatusTests {
  private static readonly string[] _stored = ["Fired=0", "Failed=1", "Skipped=2", "TriggeredEarly=3", "Succeeded=4", "DeadLettered=5", "Canceled=6"];

  [Test]
  public async Task EachStatus_KeepsTheNumberTheDatabaseWritesAsync() {
    var declared = Enum.GetValues<ScheduleRunStatus>().Select(s => $"{s}={(short)s}").ToArray();

    await Assert.That(declared).IsEquivalentTo(_stored);
  }
}
