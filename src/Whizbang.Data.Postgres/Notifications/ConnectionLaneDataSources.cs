// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Npgsql;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// The coordination lane (#2910): the small data source the coordination stores (role election, schedules, partition
/// assignment, pending duty work, operating state, the consumer directory, multi-stream commands, the durable-signal
/// tail and retention, the instance lifecycle monitor) and the commit-order stamper's held connection open their
/// connections on. Its connections are named <c>whizbang-&lt;instance&gt;-coordination</c>. It is never the signal
/// lane: a coordination store that saturates it cannot delay a LISTEN reconnect or a signal send.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public interface ICoordinationDataSource {
  /// <summary>The lane's data source, or <see langword="null"/> when nothing usable was found.</summary>
  NpgsqlDataSource? DataSource { get; }
}

/// <summary>
/// The probe lane (#2910): the one-connection data source the database wake probes (#2909) open their connections on,
/// named <c>whizbang-&lt;instance&gt;-probe</c>. Never the signal lane.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public interface IProbeDataSource {
  /// <summary>The lane's data source, or <see langword="null"/> when nothing usable was found.</summary>
  NpgsqlDataSource? DataSource { get; }
}

/// <summary>
/// One lane's data source, owned (and disposed with the host) when the lane built it, borrowed when it fell back to
/// the application's own.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public sealed class ConnectionLaneDataSource : ICoordinationDataSource, IProbeDataSource, IAsyncDisposable {
  private readonly bool _ownsDataSource;

  /// <summary>Wraps a data source the caller owns and disposes.</summary>
  /// <param name="dataSource">The data source.</param>
  public ConnectionLaneDataSource(NpgsqlDataSource dataSource) : this(dataSource ?? throw new ArgumentNullException(nameof(dataSource)), ownsDataSource: false) {
  }

  internal ConnectionLaneDataSource(NpgsqlDataSource? dataSource, bool ownsDataSource) {
    DataSource = dataSource;
    _ownsDataSource = ownsDataSource;
  }

  /// <inheritdoc/>
  public NpgsqlDataSource? DataSource { get; }

  /// <inheritdoc/>
  public ValueTask DisposeAsync() =>
    _ownsDataSource && DataSource is not null ? DataSource.DisposeAsync() : ValueTask.CompletedTask;
}

/// <summary>The application name each lane's connections carry in <c>pg_stat_activity</c>.</summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public static class ConnectionLaneNames {
  /// <summary>
  /// The signal lane's name, <c>whizbang-&lt;instance&gt;</c>, unchanged: <c>claim_work</c> and
  /// <c>wh_live_instances</c> match it by equality to tell a live instance.
  /// </summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The application name.</returns>
  public static string Signal(Guid instanceId) => PgSharedNotifyConnection.ComputeApplicationName(instanceId);

  /// <summary>The coordination lane's name, <c>whizbang-&lt;instance&gt;-coordination</c>.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The application name.</returns>
  public static string Coordination(Guid instanceId) => Signal(instanceId) + "-coordination";

  /// <summary>The probe lane's name, <c>whizbang-&lt;instance&gt;-probe</c>.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The application name.</returns>
  public static string Probe(Guid instanceId) => Signal(instanceId) + "-probe";

  /// <summary>The maintenance lane (skeleton).</summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The name.</returns>
  public static string Maintenance(Guid instanceId) => Probe(instanceId);

  /// <summary>The maintenance slot prefix (skeleton).</summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The prefix.</returns>
  public static string MaintenanceSlotPrefix(Guid instanceId) => Probe(instanceId);

  /// <summary>A maintenance slot's name (skeleton).</summary>
  /// <param name="instanceId">The instance.</param>
  /// <param name="slot">The slot.</param>
  /// <returns>The name.</returns>
  public static string MaintenanceSlot(Guid instanceId, int slot) {
    _ = slot;
    return Probe(instanceId);
  }
}
