// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Rules;

namespace Whizbang.Contracts.Tests;

/// <summary>
/// #3536: a service and a tool that reads a running system work under the highest contracts version both support,
/// axis by axis, and a reader outside the range is told so instead of being given a guess.
/// </summary>
/// <docs>fundamentals/contracts/shared-contracts#a-reader-on-another-version</docs>
[Category("Contracts")]
public class ContractVersionTests {
  [Test]
  public async Task Current_IsTheFloorToTheNewestOfEveryAxisAsync() {
    await Assert.That(ContractVersionSupport.Current.Min).IsEqualTo(new ContractVersion(ContractSemantics.MIN_NAMING_VERSION));
    await Assert.That(ContractVersionSupport.Current.Max).IsEqualTo(new ContractVersion(ContractSemantics.NAMING_VERSION));
    await Assert.That(ContractVersionSupport.Current.Contains(ContractVersionSupport.Current.Max)).IsTrue();
  }

  [Test]
  public async Task Fingerprint_IsStable_AndDiffersByVersionAsync() {
    // SHA-256 of "naming=1", first 8 bytes: the same on every runtime and CPU.
    await Assert.That(new ContractVersion(1).Fingerprint()).IsEqualTo("b5a41e67dfb5e77f");
    await Assert.That(new ContractVersion(2).Fingerprint()).IsNotEqualTo(new ContractVersion(1).Fingerprint());
    await Assert.That(new ContractVersion(1).ToString()).IsEqualTo("naming 1");
  }

  [Test]
  public async Task AnOlderAndANewerSide_WorkUnderTheHighestVersionBothSupportAsync() {
    var older = new ContractVersionSupport(new RuleVersionRange(1, 2));
    var newer = new ContractVersionSupport(new RuleVersionRange(2, 4));

    await Assert.That(older.HighestSharedWith(newer)).IsEqualTo(new ContractVersion(2));
    await Assert.That(newer.HighestSharedWith(older)).IsEqualTo(new ContractVersion(2));
    await Assert.That(newer.ToString()).IsEqualTo("naming 2..4");
  }

  [Test]
  public async Task ASideThatAdvertisesNoRange_SupportsExactlyItsVersionAsync() {
    var service = ContractVersionSupport.Exactly(new ContractVersion(1));
    var tool = new ContractVersionSupport(new RuleVersionRange(1, 3));

    await Assert.That(tool.HighestSharedWith(service)).IsEqualTo(new ContractVersion(1));
    await Assert.That(service.Contains(new ContractVersion(2))).IsFalse();
  }

  [Test]
  public async Task TwoSidesWithNoVersionInCommon_ShareNone_SoTheReaderComputesNothingAsync() {
    var service = ContractVersionSupport.Exactly(new ContractVersion(1));
    var tool = new ContractVersionSupport(new RuleVersionRange(2, 3));

    await Assert.That(tool.HighestSharedWith(service)).IsNull();
    await Assert.That(() => tool.HighestSharedWith(null!)).Throws<ArgumentNullException>();
  }
}
