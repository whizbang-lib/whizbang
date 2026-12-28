// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// How an archive store reaches the service's own database: a connection opener and the schema the framework's tables
/// live in. Both Postgres drivers register one, and build the built-in <see cref="PostgresTableArchiveStore"/> from it,
/// so a store that keeps part of its state in the database (the Azure Blob store keeps its manifest there and moves
/// events through <c>wh_event_archive</c>) reaches the same database the same way on either driver.
/// </summary>
/// <param name="Open">
/// Opens a connection to the service's database. The caller owns and disposes it. Called in a maintenance-lane scope's
/// flow (#2910), the connection is a clone of the lane slot's instead, so a singleton built on this connection (the
/// stream disposition ledger, for one) stays on the lane while a maintenance step uses it.
/// </param>
/// <param name="Schema">The schema, unquoted; null resolves the tables through the connection's search path (the Dapper
/// driver), as the driver's other stores do.</param>
/// <docs>fundamentals/events/archive-store#the-postgres-table-store</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:PrefixTruncate_ThroughTheDriversRegistration_ArchivesThroughTheStoreAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveStoreTests.cs:AddWhizbangPostgres_RegistersTheTableArchiveStore_AndTheTruncateWritesThroughItAsync</tests>
public sealed record PostgresArchiveConnection(Func<CancellationToken, ValueTask<NpgsqlConnection>> Open, string? Schema) {
  /// <summary>
  /// Opens a connection to the service's database; in a maintenance-lane scope's flow, a clone of the slot's (#2910).
  /// </summary>
  public Func<CancellationToken, ValueTask<NpgsqlConnection>> Open { get; init; } = OnTheAmbientLane(Open);

  /// <summary>
  /// The registered connection, or, in a maintenance-lane scope (#2910), one whose opener clones the lane slot's
  /// connection: named for the slot, unpooled and with the slot's credentials, so a maintenance step that opens and
  /// disposes its own connections stays on the lane instead of drawing from the pooled data source.
  /// </summary>
  /// <param name="services">The step's scope.</param>
  /// <returns>The connection to open from.</returns>
  /// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MaintenanceLaneIntegrationTests.cs:EveryMaintenanceStep_AndTheRoleGatedWorkersCoordinator_OpenNothingOutsideTheLaneAsync</tests>
  public static PostgresArchiveConnection For(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    var registered = services.GetRequiredService<PostgresArchiveConnection>();
    return LaneConnectionOf(services) is { } lane
      ? registered with { Open = ct => OpenCloneAsync(lane, ct) }
      : registered;
  }

  /// <summary>The maintenance-lane slot's connection a scope is bound to (#2910), or null off the lane.</summary>
  /// <param name="services">A scope's provider.</param>
  /// <returns>The slot's open connection, owned by the slot: never dispose it.</returns>
  internal static NpgsqlConnection? LaneConnectionOf(IServiceProvider services) =>
    services.GetService<MaintenanceLaneConnection>()?.Connection as NpgsqlConnection;

  /// <summary>
  /// The maintenance-lane slot's connection ambient to the calling flow (<see cref="MaintenanceLaneConnection.Current"/>,
  /// #2910), for a singleton that cannot see the scope, or null off the lane.
  /// </summary>
  /// <returns>The slot's open connection, owned by the slot: never dispose it.</returns>
  internal static NpgsqlConnection? AmbientLaneConnection() => MaintenanceLaneConnection.Current as NpgsqlConnection;

  /// <summary>
  /// Wraps an opener so that a call made in a maintenance-lane scope's flow (#2910) opens a clone of the slot's
  /// connection (named for the slot, with its credentials) and any other call opens as before. A singleton that a
  /// maintenance step reaches cannot see the step's scope; this is how it stays on the lane.
  /// </summary>
  /// <param name="open">The opener off the lane.</param>
  /// <returns>The lane-aware opener.</returns>
  internal static Func<CancellationToken, ValueTask<NpgsqlConnection>> OnTheAmbientLane(Func<CancellationToken, ValueTask<NpgsqlConnection>> open) =>
    ct => AmbientLaneConnection() is { } lane ? OpenCloneAsync(lane, ct) : open(ct);

  /// <summary>Opens a clone of a lane slot's connection: named for the slot, unpooled, with its credentials.</summary>
  /// <param name="lane">The slot's open connection.</param>
  /// <param name="cancellationToken">Cancels the open.</param>
  /// <returns>The open clone, which the caller owns and disposes.</returns>
  internal static async ValueTask<NpgsqlConnection> OpenCloneAsync(NpgsqlConnection lane, CancellationToken cancellationToken) {
    if (_kept.Value is { } kept && kept.TryTake()) {
      return await kept.OpenAsync(lane, cancellationToken).ConfigureAwait(false);
    }
    var clone = await lane.CloneWithAsync(lane.ConnectionString, cancellationToken).ConfigureAwait(false);
    await clone.OpenAsync(cancellationToken).ConfigureAwait(false);
    return clone;
  }

  // The innermost keeper of the calling flow. Entered and left by methods that are not async, so the caller's flow sees it.
  private static readonly AsyncLocal<KeptLaneSession?> _kept = new();

  /// <summary>
  /// Until the result is disposed, a lane clone the calling flow opens and disposes gives its session to the next one
  /// (#3379), instead of each opening and closing a session of its own. One session is kept, never more: a clone opened
  /// while the kept one is in use has a session of its own, which closes with it, as before. Off the lane it changes
  /// nothing, since those connections are pooled already.
  /// </summary>
  /// <returns>What closes the kept session; dispose it in the flow that asked.</returns>
  /// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/LaneSessionReuseTests.cs</tests>
  internal static IAsyncDisposable KeepLaneSession() {
    var kept = new KeptLaneSession(_kept.Value);
    _kept.Value = kept;
    return kept;
  }

  /// <summary>One keeper: its clones, one at a time, come from a pool of their own, emptied when it ends.</summary>
  /// <param name="outer">The keeper in force around it.</param>
  private sealed class KeptLaneSession(KeptLaneSession? outer) : IAsyncDisposable {
    private NpgsqlConnection? _last;
    private int _taken;

    /// <summary>Takes the one session, unless a clone has it now.</summary>
    /// <returns>True when it was taken; <see cref="OpenAsync"/> opens it, and closing that clone gives it back.</returns>
    public bool TryTake() => Interlocked.Exchange(ref _taken, 1) == 0;

    public async ValueTask<NpgsqlConnection> OpenAsync(NpgsqlConnection lane, CancellationToken cancellationToken) {
      try {
        var pooled = new NpgsqlConnectionStringBuilder(lane.ConnectionString) { Pooling = true, MinPoolSize = 0 }.ConnectionString;
        var clone = await lane.CloneWithAsync(pooled, cancellationToken).ConfigureAwait(false);
        await clone.OpenAsync(cancellationToken).ConfigureAwait(false);
        clone.StateChange += (_, e) => {
          if (e.CurrentState == ConnectionState.Closed) {
            _giveBack();
          }
        };
        return _last = clone;
      } catch {
        _giveBack();
        throw;
      }
    }

    private void _giveBack() => Volatile.Write(ref _taken, 0);

    public ValueTask DisposeAsync() {
      _kept.Value = outer;
      if (_last is not null) {
        NpgsqlConnection.ClearPool(_last);
      }
      return ValueTask.CompletedTask;
    }
  }
}
