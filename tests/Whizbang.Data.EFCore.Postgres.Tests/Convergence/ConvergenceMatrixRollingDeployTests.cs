// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>The matrix through a rolling deploy.</summary>
[Category("Integration")]
[Category("Shard9")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMatrixRollingDeployTests : ConvergenceMatrixSlice {
  [Test]
  [MethodDataSource(typeof(ConvergenceMatrixSlice), nameof(Shapes))]
  public Task EachShape_WithARollingDeploy_ReachesWhatItAcceptsAsync(string shape) => RunAsync(shape, "rolling-deploy");
}
