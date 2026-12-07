// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The sizes of the instance's direct (non-pooled) connection lanes (#2910), bound from <c>Whizbang:ConnectionLanes</c>.
/// Each lane is its own small data source with its own application name, so no lane can take another's connections:
/// <list type="bullet">
///   <item><description>
///     <b>Signal</b> (<c>whizbang-&lt;instance&gt;</c>): the LISTEN connection, its self-test and the signal NOTIFY
///     sends. Reserved: nothing else draws from it.
///   </description></item>
///   <item><description>
///     <b>Coordination</b> (<c>whizbang-&lt;instance&gt;-coordination</c>): the coordination stores and the commit-order
///     stamper's held connection.
///   </description></item>
///   <item><description><b>Probe</b> (<c>whizbang-&lt;instance&gt;-probe</c>): the database wake probes.</description></item>
///   <item><description>
///     <b>Maintenance</b> (<c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>), on the maintainer-role holder only:
///     the role-gated workers and every maintenance step, on unpooled slots recycled after heavy work, slot 1
///     reserved for the light loops.
///   </description></item>
/// </list>
/// At the defaults an instance holds at most <c>SignalSize + CoordinationSize + ProbeSize</c> = 3 + 3 + 1 = 7 direct
/// connections, and the maintainer-role holder at most 7 + <c>MaintenanceSize</c> = 9, plus the pinned pool's when it is
/// enabled; at rest an instance holds the LISTEN connection and, while it stamps, the stamper's.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneOptionsTests.cs</tests>
public sealed class ConnectionLaneOptions {
  /// <summary>The configuration section the lanes bind from.</summary>
  public const string SECTION = "Whizbang:ConnectionLanes";

  /// <summary>The fewest signal connections: the held LISTEN connection and one for a send or the self-test.</summary>
  public const int MIN_SIGNAL_SIZE = 2;

  /// <summary>The fewest coordination connections: the stamper's held connection and one for every other store.</summary>
  public const int MIN_COORDINATION_SIZE = 2;

  /// <summary>The most connections any one lane may hold; a larger lane is a pool, which is what the lanes replace.</summary>
  public const int MAX_LANE_SIZE = 16;

  /// <summary>
  /// The signal lane's size. Default 3: the held LISTEN connection, plus a forced self-test's own LISTEN and NOTIFY
  /// connections, so a self-test never waits behind a send. Range 2 to 16.
  /// </summary>
  public int SignalSize { get; set; } = 3;

  /// <summary>
  /// The coordination lane's size. Default 3: the commit-order stamper's held connection while it stamps, plus two for
  /// the stores, each of which holds a connection for one short statement or transaction. Range 2 to 16.
  /// </summary>
  public int CoordinationSize { get; set; } = 3;

  /// <summary>The probe lane's size. Default 1: the wake probes run one tick at a time (#2909). Range 1 to 16.</summary>
  public int ProbeSize { get; set; } = 1;

  /// <summary>The most direct connections the lanes can hold: the sum of the three sizes.</summary>
  public int MaxDirectConnections => SignalSize + CoordinationSize + ProbeSize;

  /// <summary>The most slots the maintenance lane may hold.</summary>
  public const int MAX_MAINTENANCE_SIZE = 8;

  /// <summary>
  /// The maintenance lane's size, on the maintainer-role holder only. Default 2: slot 1 is reserved for the light,
  /// latency-sensitive loops (the checkpoint publish, the integrity delivery drain, the repair drain), so they never
  /// queue behind a heavy step, and slot 2 runs the heavy work (the maintenance pass and the integrity sweeps), one at a
  /// time. With 1, light and heavy work share the one slot. Range 1 to 8.
  /// </summary>
  public int MaintenanceSize { get; set; } = 2;

  /// <summary>
  /// Close a maintenance slot's connection after every heavy cycle, so the backend that compiled the maintenance and
  /// integrity functions exits and gives back about 12.7 MB (#2921). Default true.
  /// </summary>
  public bool RecycleAfterHeavyCycle { get; set; } = true;

  /// <summary>
  /// The longest a maintenance slot keeps one connection, in seconds; 0 for no cap. Default 600. The light slot, which
  /// does not recycle per cycle, recycles at this cap.
  /// </summary>
  public int MaxLifetimeSeconds { get; set; } = LaneConnectionRecycleSettings.DEFAULT_MAX_LIFETIME_SECONDS;

  /// <summary>
  /// The most direct connections the maintainer-role holder can hold: <see cref="MaxDirectConnections"/> plus the
  /// maintenance lane. Every other instance holds no maintenance connection.
  /// </summary>
  public int MaxDirectConnectionsOnMaintainer => MaxDirectConnections + MaintenanceSize;

  /// <summary>When a maintenance slot recycles, from <see cref="RecycleAfterHeavyCycle"/> and <see cref="MaxLifetimeSeconds"/>.</summary>
  public LaneConnectionRecycleSettings RecycleSettings => LaneConnectionRecycleSettings.From(RecycleAfterHeavyCycle, MaxLifetimeSeconds);
}

/// <summary>Rejects a lane size outside its range, naming the configuration key.</summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneOptionsTests.cs</tests>
public sealed class ConnectionLaneOptionsValidator : IValidateOptions<ConnectionLaneOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, ConnectionLaneOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    _check(failures, nameof(options.SignalSize), options.SignalSize, ConnectionLaneOptions.MIN_SIGNAL_SIZE);
    _check(failures, nameof(options.CoordinationSize), options.CoordinationSize, ConnectionLaneOptions.MIN_COORDINATION_SIZE);
    _check(failures, nameof(options.ProbeSize), options.ProbeSize, 1);
    _check(failures, nameof(options.MaintenanceSize), options.MaintenanceSize, 1, ConnectionLaneOptions.MAX_MAINTENANCE_SIZE);
    failures.AddRange(LaneConnectionRecycleSettings.Validate(options.MaxLifetimeSeconds, ConnectionLaneOptions.SECTION));
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static void _check(List<string> failures, string key, int value, int min, int max = ConnectionLaneOptions.MAX_LANE_SIZE) {
    if (value < min || value > max) {
      failures.Add(string.Create(CultureInfo.InvariantCulture,
        $"{ConnectionLaneOptions.SECTION}:{key} must be between {min} and {max}; it is {value}."));
    }
  }
}

/// <summary>Applies <c>Whizbang:ConnectionLanes</c> to <see cref="ConnectionLaneOptions"/>, AOT-safe.</summary>
/// <param name="services">The provider the host's configuration is read from; a host with none keeps the defaults.</param>
internal sealed class ConnectionLaneOptionsBinding(IServiceProvider services) : IConfigureOptions<ConnectionLaneOptions> {
  public void Configure(ConnectionLaneOptions options) {
    if (services.GetService(typeof(IConfiguration)) is not IConfiguration configuration) {
      return;
    }
    var section = configuration.GetSection(ConnectionLaneOptions.SECTION);
    if (int.TryParse(section[nameof(ConnectionLaneOptions.SignalSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var signal)) {
      options.SignalSize = signal;
    }
    if (int.TryParse(section[nameof(ConnectionLaneOptions.CoordinationSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var coordination)) {
      options.CoordinationSize = coordination;
    }
    if (int.TryParse(section[nameof(ConnectionLaneOptions.ProbeSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var probe)) {
      options.ProbeSize = probe;
    }
    if (int.TryParse(section[nameof(ConnectionLaneOptions.MaintenanceSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maintenance)) {
      options.MaintenanceSize = maintenance;
    }
    if (bool.TryParse(section[LaneConnectionRecycleSettings.RECYCLE_AFTER_HEAVY_CYCLE_KEY], out var recycle)) {
      options.RecycleAfterHeavyCycle = recycle;
    }
    if (int.TryParse(section[LaneConnectionRecycleSettings.MAX_LIFETIME_SECONDS_KEY], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lifetime)) {
      options.MaxLifetimeSeconds = lifetime;
    }
  }
}
