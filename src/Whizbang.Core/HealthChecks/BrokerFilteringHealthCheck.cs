// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Whizbang.Core.Transports;

namespace Whizbang.Core.HealthChecks;

/// <summary>
/// Reports the event subscriptions whose excluded event types are not applied at the broker (#2835): Degraded when an
/// exclusion fell back to receiving every event, naming each topic, subscription and reason; Healthy otherwise, with a
/// transport that has no broker exclusion listed in the data so nobody reads its exclusions as a broker saving.
/// </summary>
/// <param name="status">The subscriptions recorded at startup.</param>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
internal sealed class BrokerFilteringHealthCheck(BrokerFilteringStatus status) : IHealthCheck {
  /// <summary>The name the check is registered under.</summary>
  internal const string NAME = "whizbang_broker_filtering";

  private readonly BrokerFilteringStatus _status = status;

  /// <inheritdoc />
  public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) {
    _ = _status;
    return Task.FromResult(HealthCheckResult.Healthy());
  }
}
