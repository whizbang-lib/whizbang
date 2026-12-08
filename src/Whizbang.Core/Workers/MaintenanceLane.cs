// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Workers;

/// <summary>Which slot of the maintenance lane a loop borrows (#2910).</summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public enum MaintenanceLaneSlot {
  /// <summary>
  /// A heavy slot: the maintenance pass and the integrity sweeps. Its connection is closed after each cycle, so the
  /// backend that compiled the maintenance and integrity functions exits and gives its memory back (#2921).
  /// </summary>
  Heavy = 0,

  /// <summary>
  /// The reserved light slot: the latency-sensitive loops (the checkpoint publish, the integrity delivery drain, the
  /// repair drain). A heavy step never holds it, so a light loop never queues behind one. Recycled only at the cap.
  /// </summary>
  Light = 1,
}

/// <summary>
/// The maintenance lane (#2910): the few direct connections the maintainer-role holder runs fleet-wide work on, named
/// <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c> and recycled after heavy work, so that work never draws on the
/// pooled connections the hot path uses and never leaves its backend memory in one of them.
/// </summary>
/// <remarks>
/// A loop does not call this directly: it opens its scope with <see cref="MaintenanceLaneScope.CreateAsync"/>, which
/// asks the lane only on the instance whose turn it is and binds the scope's data access to the slot it borrowed.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public interface IMaintenanceLane {
  /// <summary>
  /// False when no lane could be built (no credential-bearing connection string resolves for the maintenance role):
  /// the work then stays on the pooled path, as before the lane.
  /// </summary>
  bool IsAvailable { get; }

  /// <summary>Borrows a slot, waiting a bounded time for one to be free.</summary>
  /// <param name="slot">Heavy or light.</param>
  /// <param name="cancellationToken">Cancels the wait.</param>
  /// <returns>The lease; disposing it returns the slot.</returns>
  /// <exception cref="TimeoutException">No slot was free within the lane's bound.</exception>
  ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken);

  /// <summary>
  /// This instance does not have the maintainer's turn: close every idle slot's connection now, and every borrowed
  /// one when it is returned, so an instance that lost the role holds no maintenance connection. Never blocks on a
  /// borrowed slot. Called by <see cref="MaintainerDuty.IsThisInstancesTurn"/> each time it answers no.
  /// </summary>
  void ReleaseOnRoleLoss();
}

/// <summary>One borrowed slot of the <see cref="IMaintenanceLane"/>.</summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public interface IMaintenanceLaneLease : IAsyncDisposable {
  /// <summary>The slot's connection, opened when it is not open. The slot owns it: never dispose it.</summary>
  /// <param name="cancellationToken">Cancels the open.</param>
  /// <returns>The open connection.</returns>
  ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken);

  /// <summary>Ends a cycle: closes the connection when the slot's recycle policy says so.</summary>
  /// <param name="heavyCycleEnded">True when the cycle ran heavy work.</param>
  /// <returns>True when the connection was closed.</returns>
  ValueTask<bool> EndCycleAsync(bool heavyCycleEnded);
}

/// <summary>
/// Puts a scope's data access on the maintenance lane's connection, for the driver that owns it: the EF Core driver
/// sets each of its contexts' connection, so the work coordinator and every step that opens the scoped context's
/// connection run on the slot.
/// </summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public interface IMaintenanceLaneBinder {
  /// <summary>Binds the scope's data access to <paramref name="connection"/>, before anything in the scope has used it.</summary>
  /// <param name="scopeServices">The scope's provider.</param>
  /// <param name="connection">The slot's open connection, owned by the slot.</param>
  void Bind(IServiceProvider scopeServices, DbConnection connection);
}

/// <summary>
/// The maintenance lane's connection for one scope, when the scope runs on the lane: a step that would otherwise
/// open a connection of its own (a schema reconcile, for one) uses this one instead.
/// </summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public sealed class MaintenanceLaneConnection {
  /// <summary>The slot's connection, or <see langword="null"/> when the scope is not on the lane.</summary>
  public DbConnection? Connection { get; private set; }

  /// <summary>Whether the scope runs on the lane.</summary>
  public bool IsBound => Connection is not null;

  /// <summary>Whether <paramref name="services"/> is a scope on the lane.</summary>
  /// <param name="services">A scope's provider.</param>
  /// <returns>True when the scope's data access runs on a maintenance lane slot.</returns>
  public static bool IsOnLane(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return services.GetService<MaintenanceLaneConnection>() is { IsBound: true };
  }

  internal void Bind(DbConnection connection) => Connection = connection;

  // The lane scopes open in this flow, innermost first. A scope enters its link before it is created and leaves it when
  // it is disposed, both synchronously in the caller's flow, so the link is ambient to everything that flow runs next.
  private static readonly AsyncLocal<Ambient?> _ambient = new();

  /// <summary>
  /// The slot's connection of the innermost live maintenance-lane scope opened in this asynchronous flow (#2910), or
  /// <see langword="null"/> off the lane. A singleton that cannot see the scope (the heavy-work admission, a store a
  /// maintenance step reaches through a singleton) finds the lane here. The slot owns the connection: never dispose it,
  /// and open a clone of it to run beside work already on it.
  /// </summary>
  /// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
  public static DbConnection? Current {
    get {
      for (var link = _ambient.Value; link is not null; link = link.Outer) {
        if (link.Connection is { } connection) {
          return connection;
        }
      }
      return null;
    }
  }

  /// <summary>Enters a new link in the caller's flow; call it from a method that is not <c>async</c>.</summary>
  /// <returns>The link, which the scope binds and leaves.</returns>
  internal static Ambient Enter() {
    var link = new Ambient(_ambient.Value);
    _ambient.Value = link;
    return link;
  }

  /// <summary>One lane scope's place in the flow: its slot's connection while it is bound, and the scope outside it.</summary>
  /// <param name="outer">The link that was ambient when this one was entered.</param>
  internal sealed class Ambient(Ambient? outer) {
    private volatile DbConnection? _connection;

    internal Ambient? Outer { get; } = outer;

    internal DbConnection? Connection => _connection;

    internal void Bind(DbConnection connection) => _connection = connection;

    /// <summary>
    /// Leaves the flow: the connection is no longer ambient anywhere (a task that outlives the scope sees none), and
    /// when this link is the innermost one the flow's ambient goes back to the scope outside it. Call it from a method
    /// that is not <c>async</c>.
    /// </summary>
    internal void Leave() {
      _connection = null;
      if (ReferenceEquals(_ambient.Value, this)) {
        _ambient.Value = Outer;
      }
    }
  }
}

/// <summary>
/// The scope a role-gated worker runs a cycle in (#2910): on the maintainer-role holder, a scope whose data access is
/// bound to a borrowed <see cref="IMaintenanceLane"/> slot; anywhere else, or with no lane registered, a plain scope on
/// the pooled path.
/// </summary>
/// <remarks>
/// Disposing it ends the slot's cycle (heavy for a heavy slot, unless the worker ended it itself) and returns the slot,
/// so a worker cannot forget to recycle the connection its heavy work ran on.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs</tests>
public sealed class MaintenanceLaneScope : IAsyncDisposable {
  private readonly AsyncServiceScope _scope;
  private readonly IMaintenanceLaneLease? _lease;
  private readonly DbConnection? _connection;
  // The scope's link in the flow that created it; a child shares its parent's flow and has none of its own.
  private MaintenanceLaneConnection.Ambient? _ambient;
  private bool _cycleEnded;

  private MaintenanceLaneScope(AsyncServiceScope scope, MaintenanceLaneSlot slot, IMaintenanceLaneLease? lease, DbConnection? connection) {
    _scope = scope;
    Slot = slot;
    _lease = lease;
    _connection = connection;
  }

  /// <summary>The scope's provider.</summary>
  public IServiceProvider ServiceProvider => _scope.ServiceProvider;

  /// <summary>The slot asked for.</summary>
  public MaintenanceLaneSlot Slot { get; }

  /// <summary>Whether the scope runs on a lane slot.</summary>
  public bool OnLane => _connection is not null;

  /// <summary>
  /// Opens a cycle's scope: on the lane when a lane is registered and this instance has the maintainer's turn
  /// (<see cref="MaintainerDuty.IsThisInstancesTurn"/>), otherwise a plain scope. On the lane, every
  /// <see cref="IMaintenanceLaneBinder"/> binds the scope's data access to the slot's connection before the scope is
  /// handed out, so nothing in it can have opened a pooled connection first.
  /// </summary>
  /// <param name="scopeFactory">The host's scope factory.</param>
  /// <param name="slot">Heavy or light.</param>
  /// <param name="cancellationToken">Cancels waiting for a slot and opening its connection.</param>
  /// <returns>The scope.</returns>
  /// <exception cref="TimeoutException">No slot was free within the lane's bound.</exception>
  public static ValueTask<MaintenanceLaneScope> CreateAsync(
      IServiceScopeFactory scopeFactory, MaintenanceLaneSlot slot, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(scopeFactory);
    // Not async, so the link is entered in the caller's flow and stays ambient there after the await (an async method's
    // changes to an AsyncLocal end with it).
    return _createAsync(scopeFactory, slot, MaintenanceLaneConnection.Enter(), cancellationToken);
  }

  private static async ValueTask<MaintenanceLaneScope> _createAsync(
      IServiceScopeFactory scopeFactory, MaintenanceLaneSlot slot, MaintenanceLaneConnection.Ambient ambient, CancellationToken cancellationToken) {
    var scope = scopeFactory.CreateAsyncScope();
    IMaintenanceLaneLease? lease = null;
    try {
      var services = scope.ServiceProvider;
      // The lane is the holder's alone: an instance without the turn runs (and skips) on the pooled path, and the
      // question itself tells a registered lane to let its connections go.
      if (services.GetService<IMaintenanceLane>() is not { IsAvailable: true } lane || !MaintainerDuty.IsThisInstancesTurn(services)) {
        return new MaintenanceLaneScope(scope, slot, lease: null, connection: null) { _ambient = ambient };
      }
      lease = await lane.AcquireAsync(slot, cancellationToken).ConfigureAwait(false);
      var connection = await lease.OpenAsync(cancellationToken).ConfigureAwait(false);
      _bind(services, connection);
      ambient.Bind(connection);
      return new MaintenanceLaneScope(scope, slot, lease, connection) { _ambient = ambient };
    } catch {
      ambient.Leave();
      // A slot borrowed before the failure goes back; the scope goes either way.
      if (lease is not null) {
        await lease.DisposeAsync().ConfigureAwait(false);
      }
      await scope.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>
  /// Opens a scope for one unit of this cycle's work that wants a scope of its own (an integrity delivery's handler):
  /// on this scope's slot when this scope is on the lane, borrowing nothing, so it never waits behind its own parent.
  /// Disposing it neither ends the cycle nor returns the slot. Use it only while this scope is alive.
  /// </summary>
  /// <param name="scopeFactory">The host's scope factory.</param>
  /// <returns>The child scope.</returns>
  public MaintenanceLaneScope CreateChild(IServiceScopeFactory scopeFactory) {
    ArgumentNullException.ThrowIfNull(scopeFactory);
    var scope = scopeFactory.CreateAsyncScope();
    if (_connection is null) {
      return new MaintenanceLaneScope(scope, Slot, lease: null, connection: null);
    }
    try {
      _bind(scope.ServiceProvider, _connection);
    } catch {
      scope.Dispose();
      throw;
    }
    return new MaintenanceLaneScope(scope, Slot, lease: null, connection: _connection);
  }

  /// <summary>Ends the slot's cycle now; a later dispose does not end it again. A plain or child scope has nothing to end.</summary>
  /// <param name="heavyCycleEnded">True when the cycle ran heavy work.</param>
  /// <returns>True when the slot's connection was closed.</returns>
  public async ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) {
    if (_lease is null || _cycleEnded) {
      return false;
    }
    _cycleEnded = true;
    return await _lease.EndCycleAsync(heavyCycleEnded).ConfigureAwait(false);
  }

  /// <summary>
  /// Disposes the scope (its contexts do not own the slot's connection), then, for a scope that borrowed the slot, ends
  /// the slot's cycle, as heavy for a heavy slot unless the worker ended it, and returns the slot.
  /// </summary>
  /// <returns>A task that completes when the slot is back.</returns>
  public ValueTask DisposeAsync() {
    // Not async, so the flow that disposes the scope stops seeing its slot at once, before the slot can recycle.
    _ambient?.Leave();
    return _disposeAsync();
  }

  private async ValueTask _disposeAsync() {
    await _scope.DisposeAsync().ConfigureAwait(false);
    if (_lease is null) {
      return;
    }
    try {
      await EndCycleAsync(heavyCycleEnded: Slot == MaintenanceLaneSlot.Heavy).ConfigureAwait(false);
    } finally {
      await _lease.DisposeAsync().ConfigureAwait(false);
    }
  }

  private static void _bind(IServiceProvider services, DbConnection connection) {
    services.GetService<MaintenanceLaneConnection>()?.Bind(connection);
    foreach (var binder in services.GetServices<IMaintenanceLaneBinder>()) {
      binder.Bind(services, connection);
    }
  }
}
