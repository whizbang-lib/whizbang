// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Health;

/// <summary>
/// Reports <see cref="ComponentState.Degraded"/> (never <see cref="ComponentState.Faulted"/>) while any audited
/// integrity pair has stayed pinned longer than <see cref="IntegrityHealthLogOptions.DegradedAfter"/> (#3190).
/// </summary>
/// <remarks>
/// Reads the same <see cref="StreamIntegrityMetrics.HealthReport"/> reading the integrity health gauges and
/// <see cref="IntegrityHealthLog"/> read, with no second computation. Disabled when
/// <see cref="IntegrityHealthLogOptions.DegradedAfter"/> is <see cref="TimeSpan.Zero"/>, and operational when
/// no health reading is reported on this instance (only the maintainer duty holder reads it).
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/IntegrityPinAgeHealthSourceTests.cs</tests>
public sealed class IntegrityPinAgeHealthSource : IWhizbangHealthSource {
  private readonly StreamIntegrityMetrics _metrics;
  private readonly IntegrityHealthLogOptions _options;

  /// <summary>Creates the health source over the canonical integrity health reading and options.</summary>
  /// <param name="metrics">The stream integrity metrics holding the latest health reading.</param>
  /// <param name="options">The stream integrity options; <see cref="StreamIntegrityOptions.HealthLog"/> is read.</param>
  public IntegrityPinAgeHealthSource(StreamIntegrityMetrics metrics, IOptions<StreamIntegrityOptions> options) {
    ArgumentNullException.ThrowIfNull(metrics);
    ArgumentNullException.ThrowIfNull(options);
    _metrics = metrics;
    _options = options.Value.HealthLog;
  }

  /// <inheritdoc />
  public string Component => "stream-integrity";

  /// <summary>Degraded: a pinned seal means verification stopped, not that the service stopped serving; never Faulted.</summary>
  public ComponentState WorstState => ComponentState.Degraded;

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var threshold = _options.DegradedAfter;
    if (threshold <= TimeSpan.Zero) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
    }

    var report = _metrics.HealthReport();
    if (!report.Reported) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
    }

    var degraded = report.Pairs
      .Where(p => p.PinAgeSeconds is double age && age > threshold.TotalSeconds)
      .ToList();
    if (degraded.Count == 0) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
    }

    var pairs = string.Join("; ", degraded.Select(p => string.Create(
      CultureInfo.InvariantCulture,
      $"origin '{p.OriginServiceName}' ({p.OriginServiceId}) pinned for {TimeSpan.FromSeconds(p.PinAgeSeconds!.Value):g} " +
      $"({p.UnhealableBuckets} unhealable, {p.ExhaustedBuckets} exhausted)")));
    var detail = string.Create(
      CultureInfo.InvariantCulture,
      $"integrity pair(s) pinned longer than {threshold:g}: {pairs}. What to do: {IntegrityHealthReport.DOCS_LINK} (#3190)");
    return ValueTask.FromResult(new ComponentHealth(ComponentState.Degraded, detail));
  }
}
