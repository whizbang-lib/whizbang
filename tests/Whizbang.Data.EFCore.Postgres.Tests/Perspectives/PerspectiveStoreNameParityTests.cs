// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2773: the store the runtime resolves a read model's name to is the one the generators create, for a name that fits
/// with its suffix and for one that has to be shortened.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveStoreNames.cs</code-under-test>
[Category("Shard5")]
public class PerspectiveStoreNameParityTests {
  [Test]
  [Arguments("wh_per_order")]
  [Arguments("wh_per_a_long_read_model_name_that_pushes_its_store_past_63")]
  public async Task TheRuntimesStore_IsTheGeneratorsAsync(string contract) {
    await Assert.That(PerspectiveStoreNames.Of(contract)).IsEqualTo(PerspectiveTableNaming.StoreName(contract));
    await Assert.That(PerspectiveStoreNames.Of(contract).Length).IsLessThanOrEqualTo(PostgresIdentifiers.LIMIT);
  }
}
