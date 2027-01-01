// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3159: the generated configuration and the generated schema agree on record lives for every perspective table a
/// context maps, whatever the model's shape (keyed, vector, read contract, physical fields): the <c>PerspectiveLives</c>
/// startup step finds nothing to refuse in a context the generators made, over the schema its own pass created.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveLivesAgreement.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class GeneratedContextLivesAgreementTests : EFCoreTestBase {
  [Test]
  public async Task EveryPerspectiveTableOfAGeneratedContext_KeepsLivesExactlyWhereItsModelMapsThemAsync() {
    await using var context = CreateDbContext();

    var disagreements = await PerspectiveLivesAgreement.FindAsync(context, CancellationToken.None);

    await Assert.That(disagreements.Select(d => d.ToString())).IsEmpty()
      .Because("the generators map lives where the schema pass creates them");
  }
}
