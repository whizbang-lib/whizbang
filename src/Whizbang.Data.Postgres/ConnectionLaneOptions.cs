// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The sizes of the instance's connection lanes (#2910), bound from <c>Whizbang:ConnectionLanes</c>. Each lane is its
/// own small data source with its own application name, so no lane can take another's connections:
/// <list type="bullet">
///   <item><description>
///     <b>Signal</b> (<c>whizbang-&lt;instance&gt;</c>), direct: the LISTEN connection, its self-test and the signal
///     NOTIFY sends. Reserved: nothing else draws from it.
///   </description></item>
///   <item><description>
///     <b>Coordination</b> (<c>whizbang-&lt;instance&gt;-coordination</c>), through the pooled <c>&lt;key&gt;</c>: the
///     coordination stores, which keep no session (transaction-scoped advisory locks and transaction-local settings
///     only), so a transaction-mode pooler serves them.
///   </description></item>
///   <item><description>
///     <b>Probe</b> (<c>whizbang-&lt;instance&gt;-probe</c>), through the pooled <c>&lt;key&gt;</c>: the database wake
///     probes.
///   </description></item>
///   <item><description>
///     <b>Stamper</b> (<c>whizbang-&lt;instance&gt;-stamper</c>), direct, one unpooled connection, on the stamper role
///     holder only: the commit-order stamper, kept off the pooler so no queue delays the ordering of commits.
///   </description></item>
///   <item><description>
///     <b>Maintenance</b> (<c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>), direct, on the maintainer-role holder
///     only: the role-gated workers and every maintenance step, on unpooled slots recycled after heavy work, slot 1
///     reserved for the light loops.
///   </description></item>
/// </list>
/// At the defaults every instance holds one direct connection at rest (the LISTEN connection) and at most
/// <c>SignalSize</c> = 3 at its peak (a self-test's LISTEN and NOTIFY beside it); the stamper role holder adds one, and
/// the maintainer-role holder up to <c>MaintenanceSize</c> = 2, plus the pinned pool's when it is enabled. The
/// coordination and probe lanes hold up to <c>CoordinationSize + ProbeSize</c> = 3 client connections to the pooler.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneOptionsTests.cs</tests>
public sealed class ConnectionLaneOptions {
  /// <summary>The configuration section the lanes bind from.</summary>
  public const string SECTION = "Whizbang:ConnectionLanes";

  /// <summary>The fewest signal connections: the held LISTEN connection and one for a send or the self-test.</summary>
  public const int MIN_SIGNAL_SIZE = 2;

  /// <summary>The fewest coordination connections: one, which every store takes in turn.</summary>
  public const int MIN_COORDINATION_SIZE = 1;

  /// <summary>The most connections any one lane may hold; a larger lane is a pool, which is what the lanes replace.</summary>
  public const int MAX_LANE_SIZE = 16;

  /// <summary>
  /// The signal lane's size. Default 3: the held LISTEN connection, plus a forced self-test's own LISTEN and NOTIFY
  /// connections, so a self-test never waits behind a send. Range 2 to 16.
  /// </summary>
  public int SignalSize { get; set; } = 3;

  /// <summary>
  /// The coordination lane's size, in client connections to the pooled <c>&lt;key&gt;</c>. Default 2: each store holds a
  /// connection for one short statement or transaction, so two let one store's transaction run beside another's
  /// statement. Range 1 to 16.
  /// </summary>
  public int CoordinationSize { get; set; } = 2;

  /// <summary>
  /// The probe lane's size, in client connections to the pooled <c>&lt;key&gt;</c>. Default 1: the wake probes run one
  /// tick at a time (#2909). Range 1 to 16.
  /// </summary>
  public int ProbeSize { get; set; } = 1;

  /// <summary>The default <see cref="PooledIdleLifetimeSeconds"/>: half an hour.</summary>
  public const int DEFAULT_POOLED_IDLE_LIFETIME_SECONDS = 1800;

  /// <summary>The default <see cref="PooledMinPoolSize"/>: one warm connection.</summary>
  public const int DEFAULT_POOLED_MIN_POOL_SIZE = 1;

  /// <summary>The longest <see cref="PooledIdleLifetimeSeconds"/>: a day.</summary>
  public const int MAX_POOLED_IDLE_LIFETIME_SECONDS = 86_400;

  /// <summary>
  /// How long a client connection to a transaction-mode pooler stays open while idle, in seconds, on every pooled path
  /// (the application's pool and the coordination and probe lanes) whose entry is marked
  /// <c>Whizbang:Postgres:&lt;name&gt;:TransactionPooler</c>. Default 1800, against Npgsql's 300: such a connection holds
  /// no server backend between transactions, and each new one costs the pooler a login. A
  /// <c>Connection Idle Lifetime</c> in the connection string wins. Range 10 (Npgsql's pruning interval) to 86400.
  /// </summary>
  public int PooledIdleLifetimeSeconds { get; set; } = DEFAULT_POOLED_IDLE_LIFETIME_SECONDS;

  /// <summary>
  /// How many client connections a pooled path keeps open to a transaction-mode pooler when idle, never more than the
  /// pool's maximum. Default 1, so a periodic job finds a warm connection instead of logging in again. A
  /// <c>Minimum Pool Size</c> in the connection string wins. Range 0 to 16.
  /// </summary>
  public int PooledMinPoolSize { get; set; } = DEFAULT_POOLED_MIN_POOL_SIZE;

  /// <summary>The stamper lane's size: the one connection the stamper holds for its tenure. Not configurable.</summary>
  public const int STAMPER_SIZE = 1;

  /// <summary>
  /// The most direct connections every instance holds: the signal lane. At rest it holds only the LISTEN connection.
  /// </summary>
  public int MaxDirectConnections => SignalSize;

  /// <summary>The most client connections the coordination and probe lanes hold to the pooled entry.</summary>
  public int MaxPooledConnections => CoordinationSize + ProbeSize;

  /// <summary>The most direct connections the stamper role holder holds: <see cref="MaxDirectConnections"/> plus its own.</summary>
  public int MaxDirectConnectionsOnStamper => MaxDirectConnections + STAMPER_SIZE;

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
  /// maintenance lane's slots. Every other instance holds no maintenance connection. A step that runs beside work on its
  /// slot opens a clone of the slot's connection for as long as it runs, named for the slot.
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
    _check(failures, nameof(options.PooledIdleLifetimeSeconds), options.PooledIdleLifetimeSeconds, 10,
      ConnectionLaneOptions.MAX_POOLED_IDLE_LIFETIME_SECONDS);
    _check(failures, nameof(options.PooledMinPoolSize), options.PooledMinPoolSize, 0);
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
    if (int.TryParse(section[nameof(ConnectionLaneOptions.PooledIdleLifetimeSeconds)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idle)) {
      options.PooledIdleLifetimeSeconds = idle;
    }
    if (int.TryParse(section[nameof(ConnectionLaneOptions.PooledMinPoolSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var warm)) {
      options.PooledMinPoolSize = warm;
    }
  }
}
