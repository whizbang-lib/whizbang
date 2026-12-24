// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

/// <summary>
/// The EF Core 10 line (#3167): compiled into the net10.0 build of the library and of this suite alone, so these run on
/// the net10.0 leg, against the EF Core 10 and Npgsql provider 10 packages that framework resolves.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
[Category("Shard1")]
public class EntityFrameworkCore10LineTests {
  [Test]
  public async Task Current_IsTheEfCore10LineAsync() {
    await Assert.That(EntityFrameworkCoreLine.Current).IsTypeOf<EntityFrameworkCore10Line>();
  }

  [Test]
  public async Task LoadedPackages_AreTheEfCore10LineAsync() {
    await Assert.That(ProviderCapabilities.EfCoreVersion.Major).IsEqualTo(10)
      .Because("net10.0 resolves EF Core 10 (Directory.Packages.props, WhizbangEntityFrameworkCoreVersion)");
    await Assert.That(ProviderCapabilities.NpgsqlProviderVersion.Major).IsEqualTo(10)
      .Because("net10.0 resolves the Npgsql provider 10 (WhizbangNpgsqlEntityFrameworkCoreVersion)");
  }

  [Test]
  public async Task VerifiedRanges_AreTheEfCore10LineAsync() {
    var line = new EntityFrameworkCore10Line();

    await Assert.That(line.ValidatedEfCoreMinimum).IsEqualTo(new Version(10, 0, 0));
    await Assert.That(line.ValidatedEfCoreExclusiveMaximum).IsEqualTo(new Version(11, 0, 0));
    await Assert.That(line.ValidatedNpgsqlMinimum).IsEqualTo(new Version(10, 0, 0));
    await Assert.That(line.ValidatedNpgsqlExclusiveMaximum).IsEqualTo(new Version(11, 0, 0));
  }

  /// <summary>
  /// upstream-workaround: dotnet/efcore#40026. EF Core 10.0.16 cannot read a JSON complex collection under native AOT,
  /// so this line maps a perspective row's scope as one converted value (#3297). Flip with the line's fixed release.
  /// </summary>
  [Test]
  public async Task ReadsJsonComplexCollectionsNatively_IsFalseOnTheEfCore10LineAsync() {
    await Assert.That(new EntityFrameworkCore10Line().ReadsJsonComplexCollectionsNatively).IsFalse();
  }

  [Test]
  [Arguments("10.0.0", "10.0.0", true)]
  [Arguments("10.9.9", "10.9.9", true)]
  [Arguments("9.9.9", "10.0.0", false)]
  [Arguments("11.0.0", "10.0.0", false)]
  [Arguments("10.0.0", "9.9.9", false)]
  [Arguments("10.0.0", "11.0.0", false)]
  public async Task IsValidated_IsTrueOnlyWhenBothVersionsAreInsideTheEfCore10RangesAsync(string efCore, string npgsql, bool expected) {
    await Assert.That(ProviderCapabilities.IsValidated(Version.Parse(efCore), Version.Parse(npgsql))).IsEqualTo(expected);
  }
}
