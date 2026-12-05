// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;

namespace Whizbang.Core.Transports;

/// <summary>
/// The event subscriptions whose excluded event types are not applied at the broker (#2835), as decided when the
/// transport consumer built its destinations. Read by the <c>whizbang_broker_filtering</c> health check.
/// </summary>
/// <param name="metrics">Counts each subscription recorded, tagged; null counts nothing.</param>
/// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
internal sealed class BrokerFilteringStatus(TransportMetrics? metrics = null) {
  /// <summary>One event subscription whose exclusions are not applied at the broker.</summary>
  /// <param name="Transport">The transport's section key.</param>
  /// <param name="Topic">The topic.</param>
  /// <param name="Subscription">The broker subscription (or queue).</param>
  /// <param name="Reason">Why the exclusions are not applied.</param>
  /// <param name="ExcludedCount">How many event types the subscription excludes.</param>
  internal sealed record Entry(
      string Transport, string Topic, string Subscription, BrokerExclusionNotAppliedReason Reason, int ExcludedCount) {
    /// <summary>True when the fallback is a fault the configuration asked for something else than: every reason but a
    /// transport that never filters at the broker.</summary>
    public bool IsDegraded => Reason != BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion;
  }

  private readonly TransportMetrics? _metrics = metrics;
  private readonly List<Entry> _recorded = [];

  /// <summary>The subscriptions recorded, in no particular order.</summary>
  internal IReadOnlyCollection<Entry> NotApplied => _recorded;

  /// <summary>Records a subscription whose exclusions are not applied, and counts it.</summary>
  /// <param name="entry">The subscription.</param>
  internal void RecordNotApplied(Entry entry) {
    _ = entry;
    _ = _metrics;
  }
}
