// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>The maintenance lane (skeleton).</summary>
public sealed class MaintenanceLane : IMaintenanceLane, IAsyncDisposable {
  /// <summary>The reserved light slot's number.</summary>
  public const int LIGHT_SLOT = 1;

  /// <summary>How long a wait goes before it is logged.</summary>
  public static readonly TimeSpan LongWait = TimeSpan.FromSeconds(60);

  /// <summary>The longest a wait for a slot goes.</summary>
  public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

  private MaintenanceLane(int size) => Size = size;

  /// <summary>The number of slots.</summary>
  public int Size { get; }

  /// <summary>Builds the lane (skeleton).</summary>
  /// <param name="connectionString">The connection string.</param>
  /// <param name="instanceId">The instance.</param>
  /// <param name="options">The options.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <param name="configure">Configures each slot.</param>
  /// <returns>The lane.</returns>
  public static MaintenanceLane Create(string connectionString, Guid instanceId, ConnectionLaneOptions options,
      ILogger logger, TimeProvider timeProvider, Action<NpgsqlDataSourceBuilder>? configure = null) {
    _ = (connectionString, instanceId, logger, timeProvider, configure);
    return new MaintenanceLane(options.MaintenanceSize);
  }

  internal static int SlotNumberOf(IMaintenanceLaneLease lease) => lease is null ? -1 : 0;

  internal static string ApplicationNameOf(IMaintenanceLaneLease lease) => lease is null ? "-" : string.Empty;

  /// <inheritdoc />
  public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    throw new NotSupportedException($"skeleton {slot} {Size} {cancellationToken.IsCancellationRequested}");

  /// <inheritdoc />
  public void ReleaseOnRoleLoss() {
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
