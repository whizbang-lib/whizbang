// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>The matrix with the consumer on an earlier release.</summary>
[Category("Integration")]
[Category("Shard8")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMatrixEarlierConsumerTests : ConvergenceMatrixSlice {
  [Test]
  [MethodDataSource(typeof(ConvergenceMatrixSlice), nameof(Shapes))]
  public Task EachShape_WithAnEarlierConsumer_ReachesWhatItAcceptsAsync(string shape) => RunAsync(shape, "earlier-consumer");
}
