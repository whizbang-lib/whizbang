// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Counts what the service's erasure cascade clears (#3009), whichever <see cref="ISubjectErasureCascade"/> is
/// registered: the follower cascades through this. A cascade that throws is recorded as stalled, with the erasure's
/// commit time, until a cascade completes; what a cascade cleared is counted when it completes, so an erasure that is
/// cascaded again after a failure is counted once.
/// </summary>
/// <param name="inner">The service's cascade.</param>
/// <param name="metrics">The service's subject data protection meters.</param>
/// <docs>operations/observability/metrics#subject-data-protection</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectDataProtectionMetricsTests.cs</tests>
internal sealed class MeteredSubjectErasureCascade(ISubjectErasureCascade inner, SubjectDataProtectionMetrics metrics) : ISubjectErasureCascade {
  /// <inheritdoc />
  public async ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(erasure);
    SubjectErasureOutcome outcome;
    try {
      outcome = await inner.CascadeAsync(erasure, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // Rethrown: the follower records why and leaves its cursor; this only dates the stall for the meters.
      metrics.RecordStalled(erasure.ErasedAt);
      throw;
    }
    metrics.CountCascade(outcome);
    metrics.RecordStalled(null);
    return outcome;
  }
}
