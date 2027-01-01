// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>The matrix with restarts during audits and repairs.</summary>
[Category("Integration")]
[Category("Shard12")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMatrixRestartsTests : ConvergenceMatrixSlice {
  [Test]
  [MethodDataSource(typeof(ConvergenceMatrixSlice), nameof(Shapes))]
  public Task EachShape_WithRestarts_ReachesWhatItAcceptsAsync(string shape) => RunAsync(shape, "restarts");
}
