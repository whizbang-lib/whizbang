// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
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
    /// <summary>True when the subscription receives everything although the configuration asked to exclude: every
    /// reason but a transport that never filters at the broker, which is working as designed.</summary>
    public bool IsDegraded => Reason != BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion;
  }

  private readonly TransportMetrics? _metrics = metrics;
  private readonly ConcurrentDictionary<(string Transport, string Topic, string Subscription), Entry> _entries = new();

  /// <summary>The subscriptions recorded, in no particular order: a snapshot, so a method rather than a property.</summary>
  /// <returns>A copy of the recorded entries.</returns>
  internal IReadOnlyCollection<Entry> GetNotApplied() => [.. _entries.Values];

  /// <summary>Records a subscription whose exclusions are not applied, replacing an earlier record of it, and counts it.</summary>
  /// <param name="entry">The subscription.</param>
  internal void RecordNotApplied(Entry entry) {
    _entries[(entry.Transport, entry.Topic, entry.Subscription)] = entry;
    _metrics?.ExclusionsNotApplied.Add(1,
      new KeyValuePair<string, object?>("transport", entry.Transport),
      new KeyValuePair<string, object?>("topic", entry.Topic),
      new KeyValuePair<string, object?>("subscription", entry.Subscription),
      new KeyValuePair<string, object?>("reason", TagOf(entry.Reason)));
  }

  /// <summary>The metric tag value of a reason.</summary>
  /// <param name="reason">The reason.</param>
  /// <returns>Its snake-case tag value.</returns>
  internal static string TagOf(BrokerExclusionNotAppliedReason reason) => reason switch {
    BrokerExclusionNotAppliedReason.FilterTooLong => "filter_too_long",
    BrokerExclusionNotAppliedReason.AbsorbedNamespace => "absorbed_namespace",
    _ => "transport_has_no_broker_exclusion",
  };
}
