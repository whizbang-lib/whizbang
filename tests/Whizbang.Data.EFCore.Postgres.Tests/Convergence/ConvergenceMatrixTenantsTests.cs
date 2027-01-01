// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>The matrix with several tenants, one broken.</summary>
[Category("Integration")]
[Category("Shard10")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMatrixTenantsTests : ConvergenceMatrixSlice {
  [Test]
  [MethodDataSource(typeof(ConvergenceMatrixSlice), nameof(ShapesBelowVolume))]
  public Task EachShape_WithTenants_ReachesWhatItAcceptsAsync(string shape) => RunAsync(shape, "tenants");
}
