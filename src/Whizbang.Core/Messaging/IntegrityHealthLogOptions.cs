// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The integrity health report in the logs (<c>Whizbang:StreamIntegrity:HealthLog</c>, #3164): whether this service's
/// data is verified, stated in the logs for an operator who reads no metrics. On by default.
/// </summary>
/// <remarks>
/// The instance holding the maintainer duty reports, on its maintenance tick: one line per origin pair that is not healthy,
/// at <see cref="Level"/>, every <see cref="Interval"/>; one Information line for the service when every pair is healthy,
/// so a quiet log is evidence of health rather than silence; and a line at once when a pair's state changes. Its numbers
/// are the integrity gauges' readings, never a second computation.
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityHealthLogOptionsTests.cs</tests>
public sealed class IntegrityHealthLogOptions {
  /// <summary>Report integrity health in the logs (<c>Whizbang:StreamIntegrity:HealthLog:Enabled</c>, default true).</summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// How often the full report is logged (<c>Whizbang:StreamIntegrity:HealthLog:Interval</c>, default 1 hour). A change
  /// of state is logged at once, whatever the interval. Checked on the maintenance tick, so the report is at most one
  /// tick late. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The level of the line for an origin pair that is not healthy (<c>Whizbang:StreamIntegrity:HealthLog:Level</c>,
  /// default <see cref="LogLevel.Warning"/>). The healthy line and the line saying a pair recovered are Information.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  public LogLevel Level { get; set; } = LogLevel.Warning;

  /// <summary>
  /// How long an integrity pair may stay pinned (unhealable or exhausted at or above the seal) before the service
  /// health check reports <see cref="Whizbang.Core.Health.ComponentState.Degraded"/>
  /// (<c>Whizbang:StreamIntegrity:HealthLog:DegradedAfter</c>, default 24 hours, #3190).
  /// <see cref="TimeSpan.Zero"/> turns the degraded check off; negative values fail validation at host start.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  public TimeSpan DegradedAfter { get; set; } = TimeSpan.FromHours(24);
}
