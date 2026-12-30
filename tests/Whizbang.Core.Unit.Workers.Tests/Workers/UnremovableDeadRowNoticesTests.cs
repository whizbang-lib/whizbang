// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3368: the count of dead rows a <c>VACUUM (FULL, VERBOSE)</c> could not remove yet, read from the message PostgreSQL
/// sends. The routine that raised it names the message, and the first number of its detail is the count, so the
/// server's message language does not matter.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/UnremovableDeadRowNotices.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
public class UnremovableDeadRowNoticesTests {
  [Test]
  [Arguments("copy_table_data", "18500 dead row versions cannot be removed yet.\nCPU: user: 0.01 s, system: 0.00 s, elapsed: 0.02 s.", 18500L)]
  [Arguments("copy_table_data", "0 dead row versions cannot be removed yet.\nCPU: user: 0.01 s, system: 0.00 s, elapsed: 0.02 s.", 0L)]
  [Arguments("copy_table_data", "Noch 42 tote Zeilenversionen.\nCPU: user: 0.01 s", 42L)]
  [Arguments("copy_table_data", "7", 7L)]
  [Arguments("copy_table_data", "no number here", 0L)]
  [Arguments("copy_table_data", null, 0L)]
  [Arguments("heap_vacuum_rel", "18500 dead row versions cannot be removed yet.", 0L)]
  [Arguments(null, null, 0L)]
  public async Task TheCount_IsTheFirstNumberOfTheCopysDetailAsync(string? routine, string? detail, long expected) {
    await Assert.That(UnremovableDeadRowNotices.Read(routine, detail)).IsEqualTo(expected);
  }
}
