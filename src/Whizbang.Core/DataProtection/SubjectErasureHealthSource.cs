// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Health;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Reports the erasure follower in the service's health (#2980): operational while it follows the key store's erasure
/// feed, degraded while its polls fail or an erasure's cascade keeps failing, naming the erasure and why, so an operator
/// sees a stalled cascade without reading logs. The key destroy has erased the data either way; what waits is clearing this
/// service's own copies.
/// </summary>
/// <param name="follower">The instance's erasure follower.</param>
/// <docs>fundamentals/security/subject-data-protection#a-stalled-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
public sealed class SubjectErasureHealthSource(SubjectErasureFollower follower) : IWhizbangHealthSource {
  private readonly SubjectErasureFollower _follower = follower ?? throw new ArgumentNullException(nameof(follower));

  /// <summary>The component name the source reports under.</summary>
  public const string COMPONENT_NAME = "subject-erasure";

  /// <inheritdoc />
  public string Component => COMPONENT_NAME;

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var fault = _follower.Fault;
    if (fault is null) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational, "following the erasure feed"));
    }
    var since = fault.Since.ToString("O", CultureInfo.InvariantCulture);
    return ValueTask.FromResult(new ComponentHealth(ComponentState.Degraded, fault.StalledAt is { } sequence
      ? $"the cascade of erasure {sequence.ToString(CultureInfo.InvariantCulture)} has failed since {since}: {fault.Reason}"
      : $"the erasure feed cannot be followed since {since}: {fault.Reason}"));
  }
}
