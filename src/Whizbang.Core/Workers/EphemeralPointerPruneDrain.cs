// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// One maintenance cycle's share of the ephemeral pointer prune (#3354): short calls, one after another, until the drain is
/// done or the cycle's budget is spent.
/// </summary>
/// <remarks>
/// <para>
/// A call is one transaction that reads one batch of pointers. Between calls the drain holds nothing: no transaction, no
/// lock, no heavy work lease and no pooled connection, so the service's messages take their turn on the connections it
/// has. The place a call reached is kept in the store, so the next call goes on from it, on this instance or another.
/// </para>
/// <para>
/// A drain that has more to read is heavy work (#2913): one short call is not, but a cycle of them loads the server for as
/// long as its budget. So the first call of a cycle, which most often answers that the prune is off or not due, asks for no
/// admission, and each one after it is admitted by itself, on the lease's own connection when the lease opened one, so the
/// drain takes one connection and never two. On the maintenance lane every call runs on the lane slot's connection. A
/// server too busy to admit the next call ends the cycle's share early.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/ephemeral-events#a-drain-is-many-short-calls</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/EphemeralPointerPruneDrainTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralPointerPruneDrainPoolTests.cs</tests>
public static class EphemeralPointerPruneDrain {
  /// <summary>The kind the drain's calls are admitted under.</summary>
  public const string HEAVY_WORK_KIND = "ephemeral-pointer-prune";

  /// <summary>Calls the prune until it has no more to read, <paramref name="budget"/> is spent, or the server is too busy.</summary>
  /// <param name="coordinator">Runs one call.</param>
  /// <param name="admission">Admits every call after the first; null where none is registered.</param>
  /// <param name="budget">How long calls are started for; the first is always made.</param>
  /// <param name="clock">Measures the budget.</param>
  /// <param name="pruned">Told what each call removed, as it ends, so a later failure loses no count.</param>
  /// <param name="cancellationToken">Stops the drain between calls, and the call under way.</param>
  /// <returns>Whether the server was too busy for the next call.</returns>
  public static async Task<bool> RunAsync(
      IWorkCoordinator coordinator, IHeavyWorkAdmission? admission, TimeSpan budget, TimeProvider clock, Action<long> pruned,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(coordinator);
    ArgumentNullException.ThrowIfNull(clock);
    ArgumentNullException.ThrowIfNull(pruned);
    var started = clock.GetTimestamp();
    var call = await coordinator.PruneAncientEphemeralPointersAsync(cancellationToken).ConfigureAwait(false);
    pruned(call.RowsPruned);
    while (call.MoreDue && clock.GetElapsedTime(started) < budget) {
      cancellationToken.ThrowIfCancellationRequested();
      var lease = admission is null ? null : await admission.TryAdmitAsync(HEAVY_WORK_KIND, cancellationToken).ConfigureAwait(false);
      if (admission is not null && lease is null) {
        return true;
      }
      await using (lease) {
        using var pinned = PinnedConnectionContext.Push((lease as IHeavyWorkLease)?.Connection ?? PinnedConnectionContext.Current);
        call = await coordinator.PruneAncientEphemeralPointersAsync(cancellationToken).ConfigureAwait(false);
      }
      pruned(call.RowsPruned);
    }
    return false;
  }
}
