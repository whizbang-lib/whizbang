// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance lane (#2910): <see cref="ConnectionLaneOptions.MaintenanceSize"/> unpooled
/// <see cref="RecyclingLaneConnection"/> slots, named <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>, that the
/// maintainer-role holder runs its role-gated workers and maintenance steps on.
/// </summary>
/// <remarks>
/// <para>
/// Slot 1 is reserved for the light, latency-sensitive loops (the checkpoint publish, the integrity delivery drain, the
/// repair drain): a heavy step never takes it, so a light loop never queues behind one. The heavy work shares slots 2
/// to N; a light loop may borrow one of them when its own is busy. With one slot, light and heavy work share it.
/// </para>
/// <para>
/// Nothing is opened until a lease opens its slot, and an instance that does not have the maintainer's turn holds
/// nothing: <see cref="ReleaseOnRoleLoss"/> closes every idle slot's connection at once and every borrowed one when it
/// comes back, so the lane exists only on the role holder.
/// </para>
/// <para>
/// A borrower waits first come, first served among the waiters a returned slot can serve. The wait is cancellable,
/// logged once when it passes <see cref="LongWait"/>, and fails with a <see cref="TimeoutException"/> at
/// <see cref="MaxWait"/>, which the waiting worker logs as a failed tick and retries on its next one.
/// </para>
/// <para>
/// What stays off the lane, by the owner's decision: the integrity receptors every instance runs
/// (<c>IntegrityManifestReceptors</c>, <c>IntegrityCheckpointReceptor</c>, <c>RedeliveryRequestReceptor</c> and the
/// redelivery reconciliation) handle messages on every instance, not the role holder's fleet-wide work, so they stay on
/// the pooled path. A step's schema-initialization connection (<c>ConnectionStrings:&lt;key&gt;-init</c>, the owner role
/// that DDL and <c>ANALYZE</c> need) is a different credential and stays its own connection.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MaintenanceLaneTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MaintenanceLaneIntegrationTests.cs</tests>
public sealed partial class MaintenanceLane : IMaintenanceLane, IAsyncDisposable {
  /// <summary>The reserved light slot's number.</summary>
  public const int LIGHT_SLOT = 1;

  /// <summary>How long a borrower waits before the wait is logged, once.</summary>
  public static readonly TimeSpan LongWait = TimeSpan.FromSeconds(60);

  /// <summary>
  /// The longest a borrower waits for a slot before it fails. Long enough for a heavy step that builds an index to end
  /// and hand its slot on; short enough that a stuck slot shows as failing ticks rather than a silent stall.
  /// </summary>
  public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

  private readonly Lock _lock = new();
  private readonly Func<int, RecyclingLaneConnection> _slotFactory;
  private readonly RecyclingLaneConnection?[] _slots;
  private readonly bool[] _busy;
  private readonly string?[] _holders;
  private readonly LinkedList<Waiter> _waiters = new();
  private readonly ILogger _logger;
  private readonly TimeProvider _timeProvider;
  private bool _releaseRequested;
  private bool _disposed;

  internal MaintenanceLane(int size, Func<int, RecyclingLaneConnection> slotFactory, ILogger logger, TimeProvider timeProvider) {
    Size = size;
    _slotFactory = slotFactory;
    _slots = new RecyclingLaneConnection?[size];
    _busy = new bool[size];
    _holders = new string?[size];
    _logger = logger;
    _timeProvider = timeProvider;
  }

  /// <summary>The number of slots.</summary>
  public int Size { get; }

  /// <summary>The connection string the slots open with, before each slot names itself; null for a lane built in a test.</summary>
  internal string? ConnectionString { get; private init; }

  /// <inheritdoc />
  public bool IsAvailable => true;

  /// <summary>Builds the lane. Opens nothing.</summary>
  /// <param name="connectionString">The maintenance role's resolved, credential-bearing connection string.</param>
  /// <param name="instanceId">The instance, whose id names the slots.</param>
  /// <param name="options">The lane options: the size and the recycle settings.</param>
  /// <param name="logger">Where a long wait is reported.</param>
  /// <param name="timeProvider">The clock waits and connection ages are read from.</param>
  /// <param name="configure">Configures each slot's data source as the service's own is (JSON, type mappings), or null.</param>
  /// <returns>The lane.</returns>
  public static MaintenanceLane Create(string connectionString, Guid instanceId, ConnectionLaneOptions options,
      ILogger logger, TimeProvider timeProvider, Action<NpgsqlDataSourceBuilder>? configure = null) {
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(logger);
    ArgumentNullException.ThrowIfNull(timeProvider);
    // Each slot appends its number to the lane's name: whizbang-<instance>-maintenance-<n>.
    var laneString = new NpgsqlConnectionStringBuilder(connectionString) {
      ApplicationName = ConnectionLaneNames.Maintenance(instanceId),
    }.ConnectionString;
    var policy = new LaneConnectionRecyclePolicy(options.RecycleSettings);
    return new MaintenanceLane(options.MaintenanceSize,
      slot => new RecyclingLaneConnection(laneString, slot.ToString(CultureInfo.InvariantCulture), policy, timeProvider, configure),
      logger, timeProvider) { ConnectionString = laneString };
  }

  /// <inheritdoc />
  public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    AcquireAsync(slot, borrower: null, cancellationToken);

  /// <inheritdoc />
  public async ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, string? borrower, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    var normalizedBorrower = _normalizeBorrower(borrower);
    Waiter waiter;
    lock (_lock) {
      ObjectDisposedException.ThrowIf(_disposed, this);
      // Asked for, so this instance has the turn again (the scope asks the duty first).
      _releaseRequested = false;
      foreach (var candidate in _candidates(slot)) {
        if (!_busy[candidate - 1]) {
          _busy[candidate - 1] = true;
          _holders[candidate - 1] = normalizedBorrower;
          return new Lease(this, candidate);
        }
      }
      waiter = new Waiter(slot, normalizedBorrower);
      _waiters.AddLast(waiter);
    }
    return new Lease(this, await _waitAsync(waiter, cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc />
  public void ReleaseOnRoleLoss() {
    List<(int Number, RecyclingLaneConnection Slot)> idle = [];
    lock (_lock) {
      if (_disposed) {
        return;
      }
      _releaseRequested = true;
      for (var i = 0; i < Size; i++) {
        if (!_busy[i] && _slots[i] is { HoldsConnection: true } open) {
          _busy[i] = true;
          _holders[i] = "role-release";
          idle.Add((i + 1, open));
        }
      }
    }
    foreach (var (number, slot) in idle) {
      try {
        slot.Release();
      } finally {
        _handBack(number);
      }
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    RecyclingLaneConnection?[] slots;
    lock (_lock) {
      if (_disposed) {
        return;
      }
      _disposed = true;
      foreach (var waiter in _waiters) {
        waiter.Served.TrySetException(new ObjectDisposedException(nameof(MaintenanceLane)));
      }
      _waiters.Clear();
      slots = [.. _slots];
    }
    foreach (var slot in slots.OfType<RecyclingLaneConnection>()) {
      await slot.DisposeAsync().ConfigureAwait(false);
    }
  }

  /// <summary>The number of the slot a lease holds.</summary>
  /// <param name="lease">A lease from this lane.</param>
  /// <returns>The slot number, from 1.</returns>
  internal static int SlotNumberOf(IMaintenanceLaneLease lease) => _leaseOf(lease).SlotNumber;

  /// <summary>The application name a lease's slot opens its connection with.</summary>
  /// <param name="lease">A lease from this lane.</param>
  /// <returns>The application name.</returns>
  internal static string ApplicationNameOf(IMaintenanceLaneLease lease) =>
    new NpgsqlConnectionStringBuilder(ConnectionStringOf(lease)).ApplicationName!;

  /// <summary>The connection string a lease's slot opens its connection with.</summary>
  /// <param name="lease">A lease from this lane.</param>
  /// <returns>The slot's connection string.</returns>
  internal static string ConnectionStringOf(IMaintenanceLaneLease lease) => _leaseOf(lease).Slot.ConnectionString;

  private static Lease _leaseOf(IMaintenanceLaneLease lease) =>
    lease as Lease ?? throw new ArgumentException("Not a maintenance lane lease.", nameof(lease));

  // Heavy work takes slots 2..N; a light loop takes slot 1, then any free heavy slot. One slot serves both.
  private IEnumerable<int> _candidates(MaintenanceLaneSlot slot) {
    if (slot == MaintenanceLaneSlot.Light || Size == 1) {
      yield return LIGHT_SLOT;
    }
    for (var number = LIGHT_SLOT + 1; number <= Size; number++) {
      yield return number;
    }
  }

  private bool _canServe(MaintenanceLaneSlot slot, int number) =>
    number != LIGHT_SLOT || slot == MaintenanceLaneSlot.Light || Size == 1;

  private async Task<int> _waitAsync(Waiter waiter, CancellationToken cancellationToken) {
    try {
      try {
        return await waiter.Served.Task.WaitAsync(LongWait, _timeProvider, cancellationToken).ConfigureAwait(false);
      } catch (TimeoutException) {
        LogLongWait(_logger, waiter.Slot, waiter.Borrower, (int)LongWait.TotalSeconds, Size, _describeHolders(waiter.Slot));
        return await waiter.Served.Task.WaitAsync(MaxWait - LongWait, _timeProvider, cancellationToken).ConfigureAwait(false);
      }
    } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) {
      _abandon(waiter);
      if (ex is TimeoutException) {
        throw new TimeoutException(string.Create(CultureInfo.InvariantCulture,
          $"No {waiter.Slot} slot of the maintenance lane came free within {MaxWait.TotalMinutes} minutes; every slot it may use stayed busy. Raise {ConnectionLaneOptions.SECTION}:{nameof(ConnectionLaneOptions.MaintenanceSize)} (now {Size}) or look for a step that does not end."), ex);
      }
      throw;
    }
  }

  // A waiter that gave up leaves the queue. Served and removed under the same lock, so a waiter no longer queued was
  // served (or the lane disposed) before it gave up.
  private void _abandon(Waiter waiter) {
    bool stillQueued;
    lock (_lock) {
      stillQueued = _waiters.Remove(waiter);
    }
    _giveBackIfServed(waiter, stillQueued);
  }

  // A slot handed to a waiter in the same instant its wait timed out or was canceled goes back, so it is never lost.
  [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification =
    "Reached only when a slot is handed to a waiter in the same instant its wait times out or is canceled; no test can order the two. The common path, a waiter that leaves the queue, is covered.")]
  private void _giveBackIfServed(Waiter waiter, bool stillQueued) {
    if (!stillQueued && waiter.Served.Task.IsCompletedSuccessfully) {
      _handBack(waiter.Served.Task.Result);
    }
  }

  private RecyclingLaneConnection _slotAt(int number) {
    lock (_lock) {
      return _slots[number - 1] ??= _slotFactory(number);
    }
  }

  private async ValueTask _returnAsync(int number) {
    RecyclingLaneConnection? release;
    lock (_lock) {
      release = _releaseRequested ? _slots[number - 1] : null;
    }
    try {
      if (release is not null) {
        // The role went while the slot was out: close it as it comes back.
        await release.ReleaseAsync().ConfigureAwait(false);
      }
    } finally {
      _handBack(number);
    }
  }

  // Gives the slot to the first waiter it can serve, or marks it free. Completed inside the lock, so a waiter that is
  // giving up at the same moment sees either its node still queued or its result set, never neither.
  private void _handBack(int number) {
    lock (_lock) {
      for (var node = _waiters.First; node is not null; node = node.Next) {
        if (_canServe(node.Value.Slot, number)) {
          _waiters.Remove(node);
          _holders[number - 1] = node.Value.Borrower;
          node.Value.Served.TrySetResult(number);
          return;
        }
      }
      _holders[number - 1] = null;
      _busy[number - 1] = false;
    }
  }

  private string _describeHolders(MaintenanceLaneSlot waitingSlot) {
    lock (_lock) {
      var parts = new List<string>();
      for (var i = 0; i < Size; i++) {
        var number = i + 1;
        if (_busy[i] && _canServe(waitingSlot, number)) {
          parts.Add($"slot {number}: {_holders[i] ?? "unknown"}");
        }
      }
      return parts.Count > 0 ? string.Join(", ", parts) : "none";
    }
  }

  private static string _normalizeBorrower(string? borrower) =>
    string.IsNullOrWhiteSpace(borrower) ? "unknown" : borrower;

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "A {Slot} borrower ({WaitingBorrower}) has waited {Seconds} s for a maintenance lane slot ({Size} slots); every slot it may use is busy (held by: {HoldingBorrowers})")]
  private static partial void LogLongWait(ILogger logger, MaintenanceLaneSlot slot, string waitingBorrower, int seconds, int size, string holdingBorrowers);

  private sealed class Waiter(MaintenanceLaneSlot slot, string borrower) {
    public MaintenanceLaneSlot Slot { get; } = slot;
    public string Borrower { get; } = borrower;
    public TaskCompletionSource<int> Served { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  private sealed class Lease(MaintenanceLane lane, int slotNumber) : IMaintenanceLaneLease {
    private int _returned;

    public int SlotNumber { get; } = slotNumber;

    public RecyclingLaneConnection Slot => lane._slotAt(SlotNumber);

    public async ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
      await Slot.AcquireAsync(cancellationToken).ConfigureAwait(false);

    public ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) => Slot.EndCycleAsync(heavyCycleEnded);

    public ValueTask DisposeAsync() =>
      Interlocked.Exchange(ref _returned, 1) == 0 ? lane._returnAsync(SlotNumber) : ValueTask.CompletedTask;
  }
}

/// <summary>
/// The lane registered when none could be built (#2910): no credential-bearing connection string resolves for the
/// maintenance role, so the maintenance and integrity work stay on the pooled path. Never borrowed.
/// </summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MaintenanceLaneTests.cs</tests>
internal sealed class UnavailableMaintenanceLane : IMaintenanceLane {
  /// <summary>The one instance.</summary>
  public static UnavailableMaintenanceLane Instance { get; } = new();

  private UnavailableMaintenanceLane() {
  }

  /// <inheritdoc />
  public bool IsAvailable => false;

  /// <inheritdoc />
  public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    throw new InvalidOperationException("No maintenance lane is configured: no credential-bearing connection string resolves for the maintenance role.");

  /// <inheritdoc />
  public void ReleaseOnRoleLoss() {
    // Nothing is ever open.
  }
}
