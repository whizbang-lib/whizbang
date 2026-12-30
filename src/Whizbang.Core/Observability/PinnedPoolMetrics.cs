// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for the pinned worker connection pool: borrow timing, borrow
/// timeouts, and connection recycle events. Tagged by worker name where
/// applicable so operators can see which workers are saturating the pool.
/// Meter name: Whizbang.Workers.PinnedPool
/// </summary>
/// <docs>fundamentals/workers/pinned-connection-pool</docs>
public sealed class PinnedPoolMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Workers.PinnedPool";
#pragma warning restore CA1707

  /// <summary>Time from borrow request to connection handed back. Tag: <c>worker</c>.</summary>
  public Histogram<double> BorrowDuration { get; }

  /// <summary>
  /// Count of borrow attempts that reached <c>BorrowTimeoutMilliseconds</c> without a connection. Tag: <c>worker</c>. A
  /// borrow with no deadline never counts here; one the server failed is an error, not a timeout.
  /// </summary>
  public PassiveCounter<long> BorrowTimeouts { get; }

  /// <summary>Count of pinned-connection recycles (driven by <c>ConnectionLifetimeSeconds</c>).</summary>
  public PassiveCounter<long> ConnectionRecycles { get; }

  /// <summary>Constructs the metrics group via the host's <see cref="WhizbangMetrics"/> meter factory when available (matches DispatcherMetrics pattern); falls back to a freshly-created <see cref="Meter"/> when the host hasn't registered metrics.</summary>
  public PinnedPoolMetrics(WhizbangMetrics? whizbangMetrics = null) {
    var meter = whizbangMetrics?.MeterFactory.Create(METER_NAME) ?? new Meter(METER_NAME);
    BorrowDuration = meter.CreateHistogram<double>(
      "whizbang.workers.pinned_pool.borrow.duration",
      "ms",
      "Time from borrow request to connection handed back by the pinned pool.");
    BorrowTimeouts = meter.CreatePassiveCounter<long>(
      "whizbang.workers.pinned_pool.borrow.timeouts",
      description: "Count of borrow attempts that timed out waiting for an available connection.");
    ConnectionRecycles = meter.CreatePassiveCounter<long>(
      "whizbang.workers.pinned_pool.connection_recycles",
      description: "Count of pinned-connection recycles (Npgsql ConnectionLifetime).");
  }
}
