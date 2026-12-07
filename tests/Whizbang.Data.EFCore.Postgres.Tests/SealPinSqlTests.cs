// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865: the store keeps one seal pin per origin (migration 982), so a restarted service, or another instance, does not
/// narrow a pinned window again.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/982_ANarrowedSealKeepsItsPin.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class SealPinSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _at = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task APin_IsKeptPerOrigin_TheLaterReplacingTheEarlierAsync() {
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var origin = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();

    await Assert.That(await coordinator.IntegrityGetSealPinAsync(origin)).IsNull().Because("nothing was pinned yet");

    await coordinator.IntegrityRecordSealPinAsync(origin, new IntegritySealPin(100, -7, 9, 4, 0, 0, 0, _at));
    await coordinator.IntegrityRecordSealPinAsync(other, new IntegritySealPin(5, 1, 1, 1, 0, 0, 0, _at));
    await coordinator.IntegrityRecordSealPinAsync(origin, new IntegritySealPin(300, 11, -12, 2, 21, -22, (3L << 32) + 1, _at.AddMinutes(5)));

    await Assert.That(await coordinator.IntegrityGetSealPinAsync(origin))
      .IsEqualTo(new IntegritySealPin(300, 11, -12, 2, 21, -22, (3L << 32) + 1, _at.AddMinutes(5))).Because("one pin per origin, the later replacing the earlier");
    await Assert.That(await coordinator.IntegrityGetSealPinAsync(other)).IsEqualTo(new IntegritySealPin(5, 1, 1, 1, 0, 0, 0, _at));
    await Assert.That(async () => await coordinator.IntegrityRecordSealPinAsync(origin, null!)).Throws<ArgumentNullException>();
  }
}
