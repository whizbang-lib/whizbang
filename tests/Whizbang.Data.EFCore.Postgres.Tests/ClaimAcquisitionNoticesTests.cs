// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The inbox rows a claim's acquisition leased, read from <c>claim_work</c>'s notice (#2958); every other notice is left
/// alone, and a claim that raises none says nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/ClaimAcquisitionNotices.cs</code-under-test>
[Category("Shard3")]
public class ClaimAcquisitionNoticesTests {
  [Test]
  public async Task TheNotice_AddsItsRows_ToWhatTheClaimCountedAsync() {
    var first = ClaimAcquisitionNotices.AddInboxAcquired("whizbang.inbox_acquired=3", null);
    var second = ClaimAcquisitionNotices.AddInboxAcquired("whizbang.inbox_acquired=2", first);

    await Assert.That(first).IsEqualTo(3);
    await Assert.That(second).IsEqualTo(5);
  }

  [Test]
  [Arguments("whizbang.outbox_acquisition_full=true")]
  [Arguments("whizbang.inbox_acquired=many")]
  [Arguments("whizbang.inbox_acquired=-1")]
  public async Task AnyOtherNotice_LeavesTheCountAsItWasAsync(string messageText) {
    await Assert.That(ClaimAcquisitionNotices.AddInboxAcquired(messageText, null)).IsNull();
    await Assert.That(ClaimAcquisitionNotices.AddInboxAcquired(messageText, 4)).IsEqualTo(4);
  }
}
