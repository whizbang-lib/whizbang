// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The clause that keeps an apply off soft-deleted records (#3028 addendum A.1): nothing under Apply or on a table with no
/// lives, the live record under Defer or Skip, read from the row itself when the driver cannot tell the table's shape.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#soft-deleted-records</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveApplyProgress.cs</code-under-test>
[Category("Unit")]
[Category("Shard3")]
public class CollectiveApplyCoverageFilterTests {
  [Test]
  [Arguments(SoftDeletedRowTreatment.Apply, true, "")]
  [Arguments(SoftDeletedRowTreatment.Inherit, true, "")]
  [Arguments(SoftDeletedRowTreatment.Defer, false, "")]
  [Arguments(SoftDeletedRowTreatment.Skip, true, " AND t.deleted_id = '00000000-0000-0000-0000-000000000000'::uuid")]
  [Arguments(SoftDeletedRowTreatment.Defer, null,
    " AND COALESCE((to_jsonb(t)->>'deleted_id')::uuid, '00000000-0000-0000-0000-000000000000'::uuid) = '00000000-0000-0000-0000-000000000000'::uuid")]
  public async Task TheFilter_KeepsDeferAndSkipToTheLiveRecord_AndAddsNothingOtherwiseAsync(
      SoftDeletedRowTreatment treatment, bool? keepsLives, string expected) =>
    await Assert.That(CollectiveApplyStamping.LiveRecordFilter(treatment, keepsLives, "t")).IsEqualTo(expected);
}
