// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

/// <summary>
/// The EF Core 11 line (#3167): compiled into the net11.0 build of the library and of this suite alone, so these run on
/// the net11.0 leg, against the EF Core 11 and Npgsql provider 11 packages that framework resolves.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
[Category("Shard1")]
public class EntityFrameworkCore11LineTests {
  [Test]
  public async Task Current_IsTheEfCore11LineAsync() {
    await Assert.That(EntityFrameworkCoreLine.Current).IsTypeOf<EntityFrameworkCore11Line>();
  }

  [Test]
  public async Task LoadedPackages_AreTheEfCore11LineAsync() {
    await Assert.That(ProviderCapabilities.EfCoreVersion.Major).IsEqualTo(11)
      .Because("net11.0 resolves EF Core 11 (Directory.Packages.props, WhizbangEntityFrameworkCoreVersion)");
    await Assert.That(ProviderCapabilities.NpgsqlProviderVersion.Major).IsEqualTo(11)
      .Because("net11.0 resolves the Npgsql provider 11 (WhizbangNpgsqlEntityFrameworkCoreVersion)");
  }

  [Test]
  public async Task VerifiedRanges_AreTheEfCore11LineAsync() {
    var line = new EntityFrameworkCore11Line();

    await Assert.That(line.ValidatedEfCoreMinimum).IsEqualTo(new Version(11, 0, 0));
    await Assert.That(line.ValidatedEfCoreExclusiveMaximum).IsEqualTo(new Version(12, 0, 0));
    await Assert.That(line.ValidatedNpgsqlMinimum).IsEqualTo(new Version(11, 0, 0));
    await Assert.That(line.ValidatedNpgsqlExclusiveMaximum).IsEqualTo(new Version(12, 0, 0));
  }

  /// <summary>
  /// upstream-workaround: dotnet/efcore#40026. EF Core 11.0.1 cannot read a JSON complex collection under native AOT,
  /// so this line maps a perspective row's scope as one converted value (#3297). Flip with the line's fixed release.
  /// </summary>
  [Test]
  public async Task ReadsJsonComplexCollectionsNatively_IsFalseOnTheEfCore11LineAsync() {
    await Assert.That(new EntityFrameworkCore11Line().ReadsJsonComplexCollectionsNatively).IsFalse();
  }

  [Test]
  [Arguments("11.0.0", "11.0.0", true)]
  [Arguments("11.9.9", "11.9.9", true)]
  [Arguments("10.9.9", "11.0.0", false)]
  [Arguments("12.0.0", "11.0.0", false)]
  [Arguments("11.0.0", "10.9.9", false)]
  [Arguments("11.0.0", "12.0.0", false)]
  public async Task IsValidated_IsTrueOnlyWhenBothVersionsAreInsideTheEfCore11RangesAsync(string efCore, string npgsql, bool expected) {
    await Assert.That(ProviderCapabilities.IsValidated(Version.Parse(efCore), Version.Parse(npgsql))).IsEqualTo(expected);
  }
}
