// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The row types the converted scope's table functions return (dotnet/efcore#40026, #3297): a row read from either
/// function is turned into the element the scope holds by the rewrite's projections.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeTables.cs</code-under-test>
[Category("Shard1")]
public class PerspectiveScopeTableRowsTests {
  [Test]
  public async Task ANewRow_HoldsAnEmptyStringNotNull_AsTheScopeElementsDoAsync() {
    var extension = new PerspectiveScopeExtensionRow();
    var principal = new PerspectiveScopePrincipalRow();

    await Assert.That(extension.Key).IsEqualTo(string.Empty)
      .Because("an extension's key is never null, as ScopeExtension.Key is not");
    await Assert.That(extension.Value).IsNull().Because("an extension's value may be absent");
    await Assert.That(principal.Value).IsEqualTo(string.Empty)
      .Because("a principal is never null, as the scope's list holds none");
  }

  [Test]
  public async Task TheProjections_TurnARowIntoTheElementTheScopeHolds_AndOrderByItsPositionAsync() {
    var extensionRow = new PerspectiveScopeExtensionRow { Key = "region", Value = "east", Ordinal = 2 };
    var principalRow = new PerspectiveScopePrincipalRow { Value = "user:a", Ordinal = 3 };

    var extension = PerspectiveScopeTables.AsExtension.Compile()(extensionRow);

    await Assert.That(extension.Key).IsEqualTo("region");
    await Assert.That(extension.Value).IsEqualTo("east");
    await Assert.That(PerspectiveScopeTables.ExtensionOrdinal.Compile()(extensionRow)).IsEqualTo(2L);
    await Assert.That(PerspectiveScopeTables.AsPrincipal.Compile()(principalRow)).IsEqualTo("user:a");
    await Assert.That(PerspectiveScopeTables.PrincipalOrdinal.Compile()(principalRow)).IsEqualTo(3L);
  }
}
