// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2958 (C4): an acquisition may skip its ownership set only behind the sole-owner fact, and that fact is read from the
/// ownership table, so it is wh_i_own's answer for every partition at once and not a second rule that can drift from it.
/// </summary>
public partial class ClaimPathsDecideThroughTheOwnershipTableGuardTests {
  private static readonly string[] _acquisitions = ["claim_orphaned_outbox", "claim_orphaned_inbox", "claim_orphaned_perspective_events"];

  [Test]
  public async Task TheSoleOwnerFact_IsReadFromTheOwnershipTableAsync() {
    var latest = _latest(_migrations());

    await Assert.That(latest.ContainsKey("_wh_i_own_every_partition")).IsTrue().Because("the sole-owner fact is one helper");
    var fact = latest["_wh_i_own_every_partition"];
    await Assert.That(fact).Contains("__SCHEMA__.wh_partition_ownership")
      .Because("the fact is read from the table wh_i_own reads, never from the published map or the registry");
    await Assert.That(fact).Contains("o.state <> 'active'").Because("a partition handing over is nobody's (571), so it denies the fact");
  }

  [Test]
  public async Task AnAcquisitionThatSkipsItsOwnershipSet_DoesSoOnlyBehindTheSoleOwnerFactAsync() {
    var latest = _latest(_migrations());

    foreach (var name in _acquisitions) {
      var body = latest[name];
      await Assert.That(body).Contains("v_all_mine BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map() AND __SCHEMA__._wh_i_own_every_partition(p_instance_id)")
        .Because($"{name} skips wh_partitions_i_own only when the ownership table says the claimer owns every partition");
      await Assert.That(body).Contains("AND NOT v_all_mine")
        .Because($"{name} reads its ownership set exactly when the claimer does not own every partition");
    }
  }
}
