// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3344: a real maintenance lane that ends a test at once when a borrow would have to wait. The lane under it decides
/// who gets which slot; an ask it cannot serve immediately is withdrawn, recorded in <see cref="Waits"/> and refused,
/// where the lane alone would hold the asker for its ten-minute bound. A test drives one flow, so an ask that has to wait
/// is waiting for a slot its own flow holds.
/// </summary>
/// <param name="lane">The real lane, whose slot rules apply.</param>
/// <param name="opens">
/// Whether a borrowed slot opens its connection. False in a test with no server: the slot hands out a connection that is
/// never opened, and nothing recycles it.
/// </param>
internal sealed class WatchedMaintenanceLane(IMaintenanceLane lane, bool opens) : IMaintenanceLane, IAsyncDisposable {
  private readonly List<string> _held = [];

  public bool IsAvailable => lane.IsAvailable;

  /// <summary>Every borrow served, as <c>Slot borrower</c>, in order.</summary>
  public List<string> Borrows { get; } = [];

  /// <summary>Every ask that had to wait, with what was held at that moment.</summary>
  public List<string> Waits { get; } = [];

  /// <summary>What is borrowed now, as <c>Slot borrower</c>.</summary>
  public IReadOnlyList<string> Held => _held;

  public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    AcquireAsync(slot, borrower: null, cancellationToken);

  public async ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, string? borrower, CancellationToken cancellationToken) {
    using var withdraw = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var ask = lane.AcquireAsync(slot, borrower, withdraw.Token).AsTask();
    var name = $"{slot} {borrower}";
    if (!ask.IsCompleted) {
      var wait = $"{name} has to wait for a slot; held: {string.Join(", ", _held)}";
      Waits.Add(wait);
      await withdraw.CancelAsync();
      await ((Task)ask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      throw new InvalidOperationException(wait);
    }
    var lease = await ask;
    Borrows.Add(name);
    _held.Add(name);
    return new Lease(this, lease, name, opens);
  }

  public void ReleaseOnRoleLoss() => lane.ReleaseOnRoleLoss();

  public ValueTask DisposeAsync() => lane is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;

  private sealed class Lease(WatchedMaintenanceLane owner, IMaintenanceLaneLease lease, string name, bool opens) : IMaintenanceLaneLease {
    public ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
      opens ? lease.OpenAsync(cancellationToken) : ValueTask.FromResult<DbConnection>(new NpgsqlConnection());

    public ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) =>
      opens ? lease.EndCycleAsync(heavyCycleEnded) : ValueTask.FromResult(heavyCycleEnded);

    public ValueTask DisposeAsync() {
      owner._held.Remove(name);
      return lease.DisposeAsync();
    }
  }
}
