// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>The matrix with messages lost in flight.</summary>
[Category("Integration")]
[Category("Shard13")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMatrixLostInFlightTests : ConvergenceMatrixSlice {
  [Test]
  [MethodDataSource(typeof(ConvergenceMatrixSlice), nameof(Shapes))]
  public Task EachShape_WithMessagesLostInFlight_ReachesWhatItAcceptsAsync(string shape) => RunAsync(shape, "lost-in-flight");
}
