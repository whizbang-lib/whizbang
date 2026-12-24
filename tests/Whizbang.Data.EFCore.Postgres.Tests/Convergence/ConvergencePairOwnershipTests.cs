// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A pair whose consumer consumes a type the origin does not own is refused when it is created. An origin with owned
/// domains reports only the types inside them (#2814), so the consumer compares nothing for such a type and every run over
/// it converges whatever the engine does: a check that passes while verifying nothing. The era of superseding history
/// before its declaration was written that way, with a contract outside the convergence namespace (#3236).
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard5")]
public class ConvergencePairOwnershipTests : EFCoreTestBase {
  [Test]
  public async Task APair_WhoseConsumerConsumesATypeTheOriginDoesNotOwn_IsRefused_NamingTheTypeAsync() {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<SupersedingProbeEmbedded>()];

    var refused = await Assert.That(async () => {
      await using var pair = await ConvergencePair.CreateAsync("consumes-a-type-the-origin-does-not-own", ConnectionString,
        DbContextOptions, types);
    }).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains(ConvergenceEmit.TypeOf<SupersedingProbeEmbedded>())
      .Because("the refusal names the type nothing would compare");
  }

  [Test]
  public async Task APair_WhoseConsumedTypesTheOriginOwns_IsCreatedAsync() {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemSettingChanged>()];

    await using var pair = await ConvergencePair.CreateAsync("consumes-only-what-the-origin-owns", ConnectionString,
      DbContextOptions, types);

    await Assert.That(pair.ConsumedTypes).IsEquivalentTo(types);
  }
}
