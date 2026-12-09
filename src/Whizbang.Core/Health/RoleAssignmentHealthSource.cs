// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Health;

/// <summary>
/// The <c>roles</c> health component (#966, requirement 9): every role held by assignment either
/// has a valid holder, or health says so. A role nobody validly holds is Degraded, never Faulted:
/// its duty work waits rather than breaking this instance, and restarting this instance would not
/// give the role a holder.
/// </summary>
/// <remarks>
/// <para>
/// A read that fails is Degraded too, with the reason, rather than an exception: the database's own
/// component reports reachability, and this one must not turn that into a second, noisier failure.
/// </para>
/// <para>
/// A successful read is kept for one observe interval (#2935): probes arrive every few seconds, and reading every
/// role's assignment on each one made the role status query the largest statement of an idle fleet. A role's holder
/// changes on the scale of its lease, so a report up to one interval old says what a fresh one would. A failed read is
/// not kept: the next probe reads again.
/// </para>
/// </remarks>
/// <docs>proposals/duty-role-assignment</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/RoleAssignmentHealthSourceTests.cs</tests>
public sealed class RoleAssignmentHealthSource : IWhizbangHealthSource {
  private readonly IRoleAssignmentReader _reader;
  private readonly RoleAssignmentOptions _options;
  private readonly IStartupStageGate? _stages;
  private readonly TimeProvider _time;
  private readonly TimeSpan _observeInterval;
  private Observation? _last;

  /// <summary>
  /// How long a successful read answers the probes that follow it when the host names no interval: the instance
  /// assignment monitor's default observe interval, 30 seconds.
  /// </summary>
  public static readonly TimeSpan DefaultObserveInterval = new InstanceAssignmentOptions().ObserveInterval;

  /// <summary>Creates the source.</summary>
  /// <param name="reader">Reads the assignments.</param>
  /// <param name="options">Which roles are held by assignment.</param>
  public RoleAssignmentHealthSource(IRoleAssignmentReader reader, IOptions<RoleAssignmentOptions> options)
    : this(reader, options, stages: null) {
  }

  /// <summary>Creates the source, reading nothing before this instance reaches the election stage (#1636).</summary>
  /// <param name="reader">Reads the assignments.</param>
  /// <param name="options">Which roles are held by assignment.</param>
  /// <param name="stages">
  /// This instance's stage gate. Before <see cref="StartupStage.Elect"/> the tables the reader reads may not exist,
  /// so the source reports Degraded without reading them. Null reads at every probe.
  /// </param>
  public RoleAssignmentHealthSource(
      IRoleAssignmentReader reader, IOptions<RoleAssignmentOptions> options, IStartupStageGate? stages)
    : this(reader, options, stages, TimeProvider.System, DefaultObserveInterval) {
  }

  /// <summary>
  /// Creates the source, keeping each successful read for <paramref name="observeInterval"/> on
  /// <paramref name="time"/> (#2935).
  /// </summary>
  /// <param name="reader">Reads the assignments.</param>
  /// <param name="options">Which roles are held by assignment.</param>
  /// <param name="stages">This instance's stage gate; null reads from the first probe on.</param>
  /// <param name="time">The clock the kept read ages on.</param>
  /// <param name="observeInterval">How long a successful read answers the probes that follow it; positive.</param>
  /// <docs>proposals/duty-role-assignment</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/RoleAssignmentHealthProbeReadsTests.cs</tests>
  public RoleAssignmentHealthSource(
      IRoleAssignmentReader reader, IOptions<RoleAssignmentOptions> options, IStartupStageGate? stages,
      TimeProvider time, TimeSpan observeInterval) {
    ArgumentNullException.ThrowIfNull(reader);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(time);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(observeInterval, TimeSpan.Zero);
    _reader = reader;
    _options = options.Value;
    _stages = stages;
    _time = time;
    _observeInterval = observeInterval;
  }

  private sealed record Observation(DateTimeOffset ReadAt, IReadOnlyList<RoleAssignmentSnapshot> Snapshots);

  /// <inheritdoc />
  public string Component => "roles";

  /// <summary>Degraded: a role nobody validly holds, or a read that fails or times out, never faults this instance.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:TheRolesAndAssignmentSources_DeclareADegradedCeilingAsync</tests>
  public ComponentState WorstState => ComponentState.Degraded;

  /// <inheritdoc />
  public async ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    if (_stages?.HasReached(StartupStage.Elect) == false) {
      return new ComponentHealth(ComponentState.Degraded,
        "role assignments are read from the Elect stage on; this instance is in an earlier one");
    }
    IReadOnlyList<RoleAssignmentSnapshot> snapshots;
    var now = _time.GetUtcNow();
    var last = Volatile.Read(ref _last);
    try {
      if (last is not null && now - last.ReadAt < _observeInterval) {
        snapshots = last.Snapshots;
      } else {
        snapshots = await _reader.ReadAssignmentsAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _last, new Observation(now, snapshots));
      }
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      throw;
#pragma warning disable CA1031 // reported, not swallowed: the failure is the Degraded detail
    } catch (Exception ex) {
#pragma warning restore CA1031
      return new ComponentHealth(ComponentState.Degraded, $"role assignments could not be read: {TypeNameFormatter.ForLog(ex.GetType())}");
    }

    var byRole = snapshots.ToDictionary(s => s.Role, StringComparer.Ordinal);
    var managed = _options.Roles.Where(_options.Manages).Order(StringComparer.Ordinal).ToList();
    var unassigned = managed
      .Where(role => _isUnassigned(role, byRole))
      .Select(role => byRole.TryGetValue(role, out var s) ? _describeUnassigned(s) : $"'{role}' unassigned (never elected)")
      .ToList();
    if (unassigned.Count > 0) {
      return new ComponentHealth(ComponentState.Degraded,
        "role unassigned: " + string.Join("; ", unassigned) + " — its duty work waits until an instance holds it");
    }

    var stalled = managed
      .Where(role => byRole.TryGetValue(role, out var s) && s.State == RoleAssignmentState.Held && s.StalledWithoutSuccessor)
      .Select(role => _describeHeld(byRole[role]) + ", stalled with no peer to take over")
      .ToList();
    if (stalled.Count > 0) {
      // #2593: the holder keeps the role (no peer could take it), so the duty is not unassigned; it is stuck, and seen.
      return new ComponentHealth(ComponentState.Degraded, "role stalled: " + string.Join("; ", stalled));
    }

    var held = managed.Select(role => byRole.TryGetValue(role, out var s) && s.State == RoleAssignmentState.Held
      ? _describeHeld(s)
      : $"'{role}' idle (held only while it runs)");
    return new ComponentHealth(ComponentState.Operational, string.Join("; ", held));
  }

  private static string _describeHeld(RoleAssignmentSnapshot s) {
    var held = string.Create(CultureInfo.InvariantCulture, $"'{s.Role}' held by {s.HolderInstanceId} at epoch {s.Epoch}, {s.PendingWork} owed");
    return s.DrainRequestedAt is null ? held : held + ", draining";
  }

  /// <summary>
  /// A standing role is unassigned unless it is held. An episodic role (the migrator) is vacant
  /// between runs by design, so only a lapsed holder, one that stopped mid-run, counts.
  /// </summary>
  private bool _isUnassigned(string role, Dictionary<string, RoleAssignmentSnapshot> byRole) {
    var found = byRole.TryGetValue(role, out var snapshot);
    if (_options.IsEpisodic(role)) {
      return found && snapshot!.State == RoleAssignmentState.Lapsed;
    }
    return !found || snapshot!.State != RoleAssignmentState.Held;
  }

  private static string _describeUnassigned(RoleAssignmentSnapshot s) => s.State == RoleAssignmentState.Lapsed
    ? $"'{s.Role}' lapsed ({s.VoidReason}) on {s.HolderInstanceId}, {s.PendingWork} owed"
    : $"'{s.Role}' vacant (last {s.LastVacatedReason ?? "never held"}), {s.PendingWork} owed";
}
