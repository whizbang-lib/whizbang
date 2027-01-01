// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The environment fence (#2712): compares where the database was bound with where it runs now, and the broker's
/// marker with the database's binding.
/// </summary>
/// <remarks>
/// <para>The decision table (the place, database host and name and environment id, is compared first):</para>
/// <list type="table">
/// <item><term>No binding</term><description>Bind it and claim the broker's marker; a marker naming another binding
/// is a foreign broker.</description></item>
/// <item><term>Same place</term><description>The marker names this binding: the same environment. No marker (the
/// broker was recreated): write it again. Another binding's marker: a foreign broker.</description></item>
/// <item><term>Another place (a restored or moved copy)</term><description>The recorded binding is never rewritten.
/// No marker: a provisional binding is recorded and its marker written, so the copy's own broker is fenced. The copy's
/// provisional marker: fenced. The recorded binding's marker: the source's broker, never fenced. Any other marker: a
/// foreign broker, never fenced.</description></item>
/// </list>
/// <para>The broker half runs only when <c>Whizbang:EnvironmentId</c> is set (several services and databases may share
/// a broker namespace, and the id is what an operator sets to say which environment this is). Without it, or without
/// a marker the broker can carry, the broker is not fenced, so outside Normal messaging is held. A transport that never
/// leaves the process registers no marker, and its broker counts as fenced whenever the database does.</para>
/// <para>A recorded identity with no environment id adopts the one now configured (an upgrade that starts setting it),
/// with an audit row, rather than isolating a database that has not moved.</para>
/// </remarks>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public sealed class EnvironmentFence {
  private readonly IEnvironmentBindingStore _store;
  private readonly IEnvironmentBrokerMarker? _marker;
  private readonly Func<string?> _environmentId;
  private readonly TimeProvider _time;
  private readonly string _instance;

  /// <summary>Creates the fence.</summary>
  /// <param name="store">The database half.</param>
  /// <param name="marker">The broker half; null when the transport never leaves the process or there is none.</param>
  /// <param name="environmentId">Reads the configured environment id.</param>
  /// <param name="timeProvider">The clock bindings are stamped with.</param>
  /// <param name="instance">Who binds: the instance's name, recorded as <see cref="EnvironmentBinding.BoundBy"/>.</param>
  public EnvironmentFence(
      IEnvironmentBindingStore store, IEnvironmentBrokerMarker? marker, Func<string?> environmentId, TimeProvider? timeProvider, string instance) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(environmentId);
    ArgumentException.ThrowIfNullOrWhiteSpace(instance);
    _store = store;
    _marker = marker;
    _environmentId = environmentId;
    _time = timeProvider ?? TimeProvider.System;
    _instance = instance;
  }

  /// <summary>The broker namespace the fence checks, or null when there is no broker marker.</summary>
  public string? BrokerNamespace => _marker?.BrokerNamespace;

  /// <summary>Runs the decision table.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The verdict.</returns>
  public Task<EnvironmentFenceResult> EvaluateAsync(CancellationToken cancellationToken) =>
    EvaluateAsync(claimForRestoredCopy: true, cancellationToken);

  /// <summary>Runs the decision table.</summary>
  /// <param name="claimForRestoredCopy">
  /// Whether a restored copy on an unmarked broker records a provisional binding and claims that broker. False when
  /// the start will be refused (<see cref="RestoreResponse.RefuseStart"/>): a service that does not start leaves
  /// nothing behind, neither a provisional binding in the restored database nor a marker on a broker it never ran on.
  /// </param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The verdict.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs:Fence_OnRestoreDetected_RefuseStart_LeavesNoProvisionalBindingAndNoBrokerMarkerAsync</tests>
  public async Task<EnvironmentFenceResult> EvaluateAsync(bool claimForRestoredCopy, CancellationToken cancellationToken) {
    var current = await _currentAsync(cancellationToken).ConfigureAwait(false);
    var recorded = await _store.ReadBindingAsync(cancellationToken).ConfigureAwait(false);
    var bound = false;
    if (recorded is null) {
      var fresh = new EnvironmentBinding(TrackedGuid.NewRandom(), current, _time.GetUtcNow(), _instance);
      recorded = await _store.BindAsync(fresh, cancellationToken).ConfigureAwait(false);
      bound = recorded.BindingId == fresh.BindingId;
    }

    if (!recorded.Identity.SameDatabaseAs(current)) {
      return await _restoredCopyAsync(recorded, current, claimForRestoredCopy, cancellationToken).ConfigureAwait(false);
    }

    if (recorded.Identity.EnvironmentId is null && current.EnvironmentId is not null) {
      // An upgrade that starts setting the environment id: the database has not moved, so it adopts the id.
      recorded = recorded with { Identity = recorded.Identity with { EnvironmentId = current.EnvironmentId } };
      await _store.RebindAsync(recorded, "the recorded binding adopted the configured environment id", cancellationToken)
        .ConfigureAwait(false);
    }

    var broker = await _checkBrokerAsync(recorded.BindingId, claim: true, cancellationToken).ConfigureAwait(false);
    if (broker == BrokerMarkerCheck.Foreign) {
      return new EnvironmentFenceResult(EnvironmentFenceVerdict.ForeignBroker, BrokerFenced: false, recorded, current, broker);
    }
    var brokerFenced = _marker is null || broker is BrokerMarkerCheck.Matches or BrokerMarkerCheck.Claimed;
    return new EnvironmentFenceResult(
      bound ? EnvironmentFenceVerdict.Bound : EnvironmentFenceVerdict.Match, brokerFenced, recorded, current, broker);
  }

  /// <summary>
  /// Binds the database and the broker to where the instance runs now, with a new binding id, and appends the audit
  /// row: the one way out of a fence verdict (a promotion after a real failover, or a drill that runs messaging inside
  /// its own bubble).
  /// </summary>
  /// <param name="reason">Why; required.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The new binding.</returns>
  public async Task<EnvironmentBinding> RebindAsync(string reason, string actor, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    var current = await _currentAsync(cancellationToken).ConfigureAwait(false);
    var binding = new EnvironmentBinding(TrackedGuid.NewRandom(), current, _time.GetUtcNow(), actor);
    await _store.RebindAsync(binding, reason, cancellationToken).ConfigureAwait(false);
    if (_marker is not null && current.EnvironmentId is not null) {
      await _marker.WriteAsync(binding.BindingId, cancellationToken).ConfigureAwait(false);
    }
    return binding;
  }

  /// <summary>
  /// A restored or moved copy. The place decided first; the marker is read in its light. The recorded binding is never
  /// rewritten and the source's marker is never claimed. A marker naming the recorded binding is the source's broker,
  /// the one the copy must not use; an unmarked broker becomes the copy's own under a provisional binding.
  /// </summary>
  private async Task<EnvironmentFenceResult> _restoredCopyAsync(
      EnvironmentBinding recorded, EnvironmentIdentity current, bool claim, CancellationToken cancellationToken) {
    var source = await _checkBrokerAsync(recorded.BindingId, claim: false, cancellationToken).ConfigureAwait(false);
    if (source is not (BrokerMarkerCheck.Absent or BrokerMarkerCheck.Foreign)) {
      // Matches (the source's broker), Unverifiable, or no broker half: the broker is not the copy's.
      return new EnvironmentFenceResult(EnvironmentFenceVerdict.RestoredCopy, BrokerFenced: false, recorded, current, source);
    }
    var provisional = await _store.ReadProvisionalAsync(current, cancellationToken).ConfigureAwait(false);
    if (source == BrokerMarkerCheck.Absent && !claim) {
      // The start will be refused: report the unmarked broker without recording or claiming anything.
      return new EnvironmentFenceResult(EnvironmentFenceVerdict.RestoredCopy, BrokerFenced: false, recorded, current, source, provisional);
    }
    if (source == BrokerMarkerCheck.Absent) {
      provisional ??= await _store.RecordProvisionalAsync(
        new EnvironmentBinding(TrackedGuid.NewRandom(), current, _time.GetUtcNow(), _instance), cancellationToken).ConfigureAwait(false);
      var claimed = await _marker!.CheckAsync(provisional.BindingId, claimIfAbsent: true, cancellationToken).ConfigureAwait(false);
      return new EnvironmentFenceResult(EnvironmentFenceVerdict.RestoredCopy,
        BrokerFenced: claimed is BrokerMarkerCheck.Claimed or BrokerMarkerCheck.Matches, recorded, current, claimed, provisional);
    }
    // Another binding's marker: the copy's own provisional one (a restart on its own broker), or a foreign broker.
    var own = provisional is null
      ? BrokerMarkerCheck.Foreign
      : await _marker!.CheckAsync(provisional.BindingId, claimIfAbsent: false, cancellationToken).ConfigureAwait(false);
    return new EnvironmentFenceResult(EnvironmentFenceVerdict.RestoredCopy,
      BrokerFenced: own == BrokerMarkerCheck.Matches, recorded, current, own, provisional);
  }

  private async Task<EnvironmentIdentity> _currentAsync(CancellationToken cancellationToken) {
    var (host, database) = await _store.CurrentDatabaseAsync(cancellationToken).ConfigureAwait(false);
    var environmentId = _environmentId();
    return new EnvironmentIdentity(
      host.ToLowerInvariant(), database, _marker?.BrokerNamespace.ToLowerInvariant(),
      string.IsNullOrWhiteSpace(environmentId) ? null : environmentId.Trim());
  }

  private async Task<BrokerMarkerCheck?> _checkBrokerAsync(Guid bindingId, bool claim, CancellationToken cancellationToken) {
    if (_marker is null) {
      return null;
    }
    if (string.IsNullOrWhiteSpace(_environmentId())) {
      return BrokerMarkerCheck.Unverifiable;
    }
    return await _marker.CheckAsync(bindingId, claim, cancellationToken).ConfigureAwait(false);
  }
}
