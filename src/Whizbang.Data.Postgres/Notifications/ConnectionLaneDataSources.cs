// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Npgsql;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// The coordination lane (#2910): the small data source the coordination stores (role election, schedules, partition
/// assignment, pending duty work, operating state, the consumer directory, multi-stream commands, the durable-signal
/// tail and retention, the instance lifecycle monitor) open their connections on, through the pooled
/// <c>&lt;key&gt;</c>: they keep no session, so a transaction-mode pooler serves them. Its connections are named
/// <c>whizbang-&lt;instance&gt;-coordination</c>. It is never the signal lane: a coordination store that saturates it
/// cannot delay a LISTEN reconnect or a signal send.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public interface ICoordinationDataSource {
  /// <summary>The lane's data source, or <see langword="null"/> when nothing usable was found.</summary>
  NpgsqlDataSource? DataSource { get; }
}

/// <summary>
/// The probe lane (#2910): the one-connection data source the database wake probes (#2909) open their connections on,
/// through the pooled <c>&lt;key&gt;</c>, named <c>whizbang-&lt;instance&gt;-probe</c>. Never the signal lane.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public interface IProbeDataSource {
  /// <summary>The lane's data source, or <see langword="null"/> when nothing usable was found.</summary>
  NpgsqlDataSource? DataSource { get; }
}

/// <summary>
/// The stamper lane (#2910): the commit-order stamper's one direct, unpooled connection, named
/// <c>whizbang-&lt;instance&gt;-stamper</c> and opened only while this instance holds the stamper's role.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public interface IStamperDataSource {
  /// <summary>The lane's data source, or <see langword="null"/> when nothing usable was found.</summary>
  NpgsqlDataSource? DataSource { get; }
}

/// <summary>
/// One lane's data source, owned (and disposed with the host) when the lane built it, borrowed when it fell back to
/// the application's own.
/// </summary>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
public sealed class ConnectionLaneDataSource : ICoordinationDataSource, IProbeDataSource, IStamperDataSource, IAsyncDisposable {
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

  /// <summary>
  /// The datastore probe's name, <c>whizbang-&lt;instance&gt;-datastore</c> (#2988): one session per instance, outside
  /// every pool, that asks whether the database answers.
  /// </summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The application name.</returns>
  public static string Datastore(Guid instanceId) => Signal(instanceId) + "-datastore";

  /// <summary>The stamper lane's name, <c>whizbang-&lt;instance&gt;-stamper</c>.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The application name.</returns>
  public static string Stamper(Guid instanceId) => Signal(instanceId) + "-stamper";

  /// <summary>
  /// The maintenance lane's name, <c>whizbang-&lt;instance&gt;-maintenance</c>: each slot appends its number to it (see
  /// <see cref="MaintenanceSlot"/>).
  /// </summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The lane's application name, without a slot number.</returns>
  public static string Maintenance(Guid instanceId) => Signal(instanceId) + "-maintenance";

  /// <summary>
  /// What every maintenance slot's name starts with, <c>whizbang-&lt;instance&gt;-maintenance-</c>: a reader of
  /// <c>pg_stat_activity</c> (the heavy-work admission count, an operator's query) counts the lane's backends by it.
  /// </summary>
  /// <param name="instanceId">The instance.</param>
  /// <returns>The prefix.</returns>
  public static string MaintenanceSlotPrefix(Guid instanceId) => Maintenance(instanceId) + "-";

  /// <summary>A maintenance slot's name, <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>; slot 1 is the light slot.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <param name="slot">The slot's number, from 1.</param>
  /// <returns>The application name.</returns>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is less than 1.</exception>
  public static string MaintenanceSlot(Guid instanceId, int slot) {
    ArgumentOutOfRangeException.ThrowIfLessThan(slot, 1);
    return MaintenanceSlotPrefix(instanceId) + slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
  }
}
