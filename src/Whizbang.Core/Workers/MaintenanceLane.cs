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

  /// <summary>Borrows a slot on behalf of a named worker or operation, waiting a bounded time for one to be free.</summary>
  /// <param name="slot">Heavy or light.</param>
  /// <param name="borrower">Optional diagnostic name of the waiting worker or operation.</param>
  /// <param name="cancellationToken">Cancels the wait.</param>
  /// <returns>The lease; disposing it returns the slot.</returns>
  /// <exception cref="TimeoutException">No slot was free within the lane's bound.</exception>
  ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, string? borrower, CancellationToken cancellationToken) =>
    AcquireAsync(slot, cancellationToken);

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

  /// <summary>
  /// The lane this binder's data access runs on (#2939), given the lane the host registered: that lane by default; in a
  /// host whose contexts reach more than one database, the lane of this binder's own database, so a context is never
  /// bound to a connection on another database; or <see langword="null"/> when its database has no lane, so its data
  /// access stays on the pooled path. The host lane's <see cref="IMaintenanceLane.ReleaseOnRoleLoss"/> lets go of every
  /// lane a binder names here.
  /// </summary>
  /// <param name="hostLane">The registered <see cref="IMaintenanceLane"/>.</param>
  /// <returns>The lane to bind on, or <see langword="null"/> for none.</returns>
  /// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs:ABinderOnAnotherDatabase_IsBoundToItsOwnLanesSlot_BorrowedForTheSameCycleAsync</tests>
  IMaintenanceLane? LaneOf(IMaintenanceLane hostLane) => hostLane;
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

  internal void Bind(DbConnection connection, Action<IServiceProvider> bindChild) {
    Connection = connection;
    BindChild = bindChild;
  }

  /// <summary>Binds another scope to this scope's slots (<see cref="MaintenanceLaneScope.CreateChildOf"/>); null off the lane.</summary>
  internal Action<IServiceProvider>? BindChild { get; private set; }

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
  // #2939: each lane's open connection in this cycle, the host lane's first, and the slots borrowed from the others.
  private readonly LaneConnections? _lanes;
  // The scope's link in the flow that created it; a child shares its parent's flow and has none of its own.
  private MaintenanceLaneConnection.Ambient? _ambient;
  private bool _cycleEnded;

  private MaintenanceLaneScope(AsyncServiceScope scope, MaintenanceLaneSlot slot, IMaintenanceLaneLease? lease, LaneConnections? lanes) {
    _scope = scope;
    Slot = slot;
    _lease = lease;
    _lanes = lanes;
  }

  /// <summary>The scope's provider.</summary>
  public IServiceProvider ServiceProvider => _scope.ServiceProvider;

  /// <summary>The slot asked for.</summary>
  public MaintenanceLaneSlot Slot { get; }

  /// <summary>Whether the scope runs on a lane slot.</summary>
  public bool OnLane => _lanes is not null;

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
      IServiceScopeFactory scopeFactory, MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    CreateAsync(scopeFactory, slot, borrower: null, cancellationToken);

  /// <summary>
  /// Opens a cycle's scope on the lane with a diagnostic borrower name.
  /// </summary>
  /// <param name="scopeFactory">The host's scope factory.</param>
  /// <param name="slot">Heavy or light.</param>
  /// <param name="borrower">Optional diagnostic name of the worker or operation.</param>
  /// <param name="cancellationToken">Cancels waiting for a slot and opening its connection.</param>
  /// <returns>The scope.</returns>
  /// <exception cref="TimeoutException">No slot was free within the lane's bound.</exception>
  public static ValueTask<MaintenanceLaneScope> CreateAsync(
      IServiceScopeFactory scopeFactory, MaintenanceLaneSlot slot, string? borrower, CancellationToken cancellationToken) =>
    CreateAsync(scopeFactory, slot, borrower, shouldAcquireLane: null, cancellationToken);

  internal static ValueTask<MaintenanceLaneScope> CreateAsync(
      IServiceScopeFactory scopeFactory,
      MaintenanceLaneSlot slot,
      string? borrower,
      Func<IServiceProvider, bool>? shouldAcquireLane,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(scopeFactory);
    // Not async, so the link is entered in the caller's flow and stays ambient there after the await (an async method's
    // changes to an AsyncLocal end with it).
    return _createAsync(scopeFactory, slot, borrower, shouldAcquireLane, MaintenanceLaneConnection.Enter(), cancellationToken);
  }

  private static async ValueTask<MaintenanceLaneScope> _createAsync(
      IServiceScopeFactory scopeFactory,
      MaintenanceLaneSlot slot,
      string? borrower,
      Func<IServiceProvider, bool>? shouldAcquireLane,
      MaintenanceLaneConnection.Ambient ambient,
      CancellationToken cancellationToken) {
    var scope = scopeFactory.CreateAsyncScope();
    IMaintenanceLaneLease? lease = null;
    LaneConnections? lanes = null;
    try {
      var services = scope.ServiceProvider;
      // The lane is the holder's alone: an instance without the turn runs (and skips) on the pooled path, and the
      // question itself tells a registered lane to let its connections go. When an optional fast in-memory predicate says
      // the tick has no work, avoid occupying a lane slot at all.
      if (services.GetService<IMaintenanceLane>() is not { IsAvailable: true } lane
          || !MaintainerDuty.IsThisInstancesTurn(services)
          || (shouldAcquireLane is not null && !shouldAcquireLane(services))) {
        return new MaintenanceLaneScope(scope, slot, lease: null, lanes: null) { _ambient = ambient };
      }
      lease = await lane.AcquireAsync(slot, borrower, cancellationToken).ConfigureAwait(false);
      lanes = new LaneConnections(lane, await lease.OpenAsync(cancellationToken).ConfigureAwait(false));
      await lanes.BindAsync(services, slot, cancellationToken).ConfigureAwait(false);
      ambient.Bind(lanes.HostConnection);
      return new MaintenanceLaneScope(scope, slot, lease, lanes) { _ambient = ambient };
    } catch {
      ambient.Leave();
      // Every slot borrowed before the failure goes back, another database's first; the scope goes either way.
      if (lanes is not null) {
        await lanes.ReturnOthersAsync().ConfigureAwait(false);
      }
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
    if (_lanes is null) {
      return new MaintenanceLaneScope(scope, Slot, lease: null, lanes: null);
    }
    try {
      _lanes.BindChild(scope.ServiceProvider);
    } catch {
      scope.Dispose();
      throw;
    }
    // The child shares the parent's connections and returns nothing: the parent's cycle owns the slots.
    return new MaintenanceLaneScope(scope, Slot, lease: null, lanes: _lanes);
  }

  /// <summary>
  /// Opens a scope for one unit of work of the cycle that <paramref name="services"/> is the scope of (#3379), for a
  /// maintenance step, which has its scope's provider only: on the same slot when that scope is on the lane, borrowing
  /// nothing, otherwise a plain scope. Every such scope shares the one connection, so use them from one flow, never two at
  /// once, and only while the cycle's scope is alive.
  /// </summary>
  /// <param name="services">The cycle's scope, or a scope opened by this method.</param>
  /// <returns>The scope, which the caller disposes.</returns>
  /// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs:AChildOfAStepsProvider_RunsOnTheSameSlot_BorrowingNothing_AndIsPlainOffTheLaneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceLaneScopeTests.cs:AChildOfAStepsProvider_WhoseBindingFails_IsDisposedAsync</tests>
  public static AsyncServiceScope CreateChildOf(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
    try {
      services.GetService<MaintenanceLaneConnection>()?.BindChild?.Invoke(scope.ServiceProvider);
      return scope;
    } catch {
      scope.Dispose();
      throw;
    }
  }

  /// <summary>Ends the slot's cycle now; a later dispose does not end it again. A plain or child scope has nothing to end.</summary>
  /// <param name="heavyCycleEnded">True when the cycle ran heavy work.</param>
  /// <returns>True when the slot's connection was closed.</returns>
  public async ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) {
    if (_lease is null || _cycleEnded) {
      return false;
    }
    _cycleEnded = true;
    await _lanes!.EndOthersAsync(heavyCycleEnded).ConfigureAwait(false);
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
      try {
        await _lanes!.ReturnOthersAsync().ConfigureAwait(false);
      } finally {
        await _lease.DisposeAsync().ConfigureAwait(false);
      }
    }
  }

  /// <summary>
  /// One cycle's connections, by lane (#2939): the host lane's, then one slot of each other lane a binder names, borrowed
  /// for the same cycle and the same kind of slot, in the binders' order, so two cycles never wait on each other's slots
  /// in opposite orders.
  /// </summary>
  /// <param name="hostLane">The registered lane.</param>
  /// <param name="hostConnection">Its slot's open connection.</param>
  private sealed class LaneConnections(IMaintenanceLane hostLane, DbConnection hostConnection) {
    private readonly Dictionary<IMaintenanceLane, DbConnection> _connections =
      new(ReferenceEqualityComparer.Instance) { [hostLane] = hostConnection };
    private readonly List<IMaintenanceLaneLease> _others = [];

    public DbConnection HostConnection { get; } = hostConnection;

    // Binds every binder to its lane's connection, borrowing a slot of each other lane the first time one is named.
    public async ValueTask BindAsync(IServiceProvider services, MaintenanceLaneSlot slot, CancellationToken cancellationToken) {
      _bindHolder(services);
      foreach (var binder in services.GetServices<IMaintenanceLaneBinder>()) {
        if (binder.LaneOf(hostLane) is not { } lane) {
          continue;
        }
        if (!_connections.TryGetValue(lane, out var connection)) {
          var lease = await lane.AcquireAsync(slot, cancellationToken).ConfigureAwait(false);
          _others.Add(lease);
          connection = await lease.OpenAsync(cancellationToken).ConfigureAwait(false);
          _connections[lane] = connection;
        }
        binder.Bind(services, connection);
      }
    }

    // Every lane a binder names is open already: the parent bound the same binders.
    public void BindChild(IServiceProvider services) {
      _bindHolder(services);
      foreach (var binder in services.GetServices<IMaintenanceLaneBinder>()) {
        if (binder.LaneOf(hostLane) is { } lane) {
          binder.Bind(services, _connections[lane]);
        }
      }
    }

    // The scope's connection holder, when the host registers one, names the host lane's connection.
    private void _bindHolder(IServiceProvider services) => services.GetService<MaintenanceLaneConnection>()?.Bind(HostConnection, BindChild);

    public async ValueTask EndOthersAsync(bool heavyCycleEnded) {
      foreach (var lease in _others) {
        _ = await lease.EndCycleAsync(heavyCycleEnded).ConfigureAwait(false);
      }
    }

    // Returns the other lanes' slots, once.
    public async ValueTask ReturnOthersAsync() {
      foreach (var lease in _others) {
        await lease.DisposeAsync().ConfigureAwait(false);
      }
      _others.Clear();
    }
  }
}
