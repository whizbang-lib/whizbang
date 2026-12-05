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
    var entries = _status.GetNotApplied()
      .OrderBy(e => e.Transport, StringComparer.Ordinal)
      .ThenBy(e => e.Topic, StringComparer.Ordinal)
      .ThenBy(e => e.Subscription, StringComparer.Ordinal)
      .ToList();
    var data = entries.ToDictionary(
      e => $"{e.Transport}:{e.Topic}/{e.Subscription}",
      e => (object)$"{e.Reason}: {e.ExcludedCount} excluded event type(s) delivered and discarded at the receive boundary");

    var degraded = entries.Where(e => e.IsDegraded).ToList();
    if (degraded.Count > 0) {
      return Task.FromResult(HealthCheckResult.Degraded(
        "Excluded event types are not applied at the broker, so these subscriptions receive every event on their topic: "
        + string.Join("; ", degraded.Select(e => $"{e.Topic}/{e.Subscription} ({e.Reason})")),
        data: data));
    }
    return Task.FromResult(entries.Count == 0
      ? HealthCheckResult.Healthy("Excluded event types are applied at the broker where configured")
      : HealthCheckResult.Healthy(
        "The transport has no broker-side exclusion: excluded event types are delivered and discarded at the receive boundary",
        data));
  }
}
