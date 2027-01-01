// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Notifications;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Slice 26 commit-order stamper. Allocates <c>commit_sequence</c> values via
/// <c>stamp_pending_commit_sequences</c> on every wake. Singleton per service schema:
/// every instance of the service runs the worker, but only the holder of the stamper's role
/// (<see cref="CommitOrderStamperOptions.ROLE"/>) stamps. Non-holders wait for the role.
///
/// <para>
/// Wake sources:
/// </para>
/// <list type="bullet">
/// <item><description><strong>The commit doorbell on the signal bus</strong> (<see cref="RowsCommittedSignal"/>, #2046):
/// sub-ms wake from <c>_emit_event_store_chain</c> after commit. The bus's transport LISTENs on the one shared
/// connection; the stamper subscribes to the signal and owns no channel.</description></item>
/// <item><description><strong>Polling tick</strong> — <see cref="CommitOrderStamperOptions.PollingInterval"/>.
/// Correctness floor; runs unconditionally on the role holder, so the system stamps
/// even when LISTEN is unavailable (gate reports IsAvailable=false → wake won't fire from
/// NOTIFY; polling tick keeps stamping anyway).</description></item>
/// </list>
///
/// <para>
/// <b>Leadership is a role (#966, #2044).</b> The stamper leads only through its duty elector; it
/// holds no lock of its own. Under the Postgres elector the role is an assignment: one holder per
/// schema, won by a vote, kept by the stamping loop itself (each iteration verifies the grant, which
/// renews the lease, and the loop never sleeps longer than one renew interval), and every stamp is
/// fenced by the holder's epoch in the same transaction, so a stamper that lost the role cannot
/// stamp. A non-holder waits for the retry interval or for the role's release to be announced on the bus
/// (<see cref="RoleReleasedSignal"/>). A
/// newer-version instance asking for the role gets it after the stamp in progress. A holder that
/// dies stops renewing, and the role goes to the next vote once its lease lapses or the one
/// liveness rule has the instance reaped. With no elector registered, the stamper says so and
/// does not lead.
/// </para>
/// <para>
/// The stamping connection is held for the tenure on the stamper lane (#2910): one direct, unpooled connection named
/// <c>whizbang-&lt;instance&gt;-stamper</c>, resolved for <see cref="Whizbang.Core.Configuration.ConnectionRole.Stamper"/>
/// (<c>&lt;key&gt;-direct</c>, then <c>&lt;key&gt;</c>). Each stamp is one transaction and no session state survives
/// between statements, so a transaction-pooling front end could serve it; it stays direct so no pooler queue delays the
/// ordering of commits.
/// </para>
/// </summary>
/// <docs>fundamentals/work-coordinator/commit-sequence</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Notifications/PgNotificationStackStartupGateTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public sealed partial class PgCommitOrderStamperWorker(
  IOptions<WhizbangNotificationOptions> notificationOptions,
  IOptions<CommitOrderStamperOptions> stamperOptions,
  IConfiguration configuration,
  ISignalBus signalBus,
  ILogger<PgCommitOrderStamperWorker> logger,
  IDutyElector? dutyElector = null,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  IStamperDataSource? stamperDataSource = null,
  INotifySignalingGate? notifySignalingGate = null,
  TimeProvider? timeProvider = null
) : BackgroundService {
  private readonly WhizbangNotificationOptions _notificationOptions = notificationOptions?.Value ?? throw new ArgumentNullException(nameof(notificationOptions));
  private readonly CommitOrderStamperOptions _stamperOptions = stamperOptions?.Value ?? throw new ArgumentNullException(nameof(stamperOptions));
  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
  private readonly ISignalBus _signalBus = signalBus ?? throw new ArgumentNullException(nameof(signalBus));
  private readonly ILogger<PgCommitOrderStamperWorker> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private readonly INotificationConnectionStringFallback? _connectionStringFallback = connectionStringFallback;
  private readonly INotifySignalingGate? _notifySignalingGate = notifySignalingGate;
  // The size the next stamp asks for, carried from call to call. Only the loop below reads or writes it, and only one
  // instance holds the role, so it needs no synchronization of its own.
  // Initializers run in order: _stamperOptions above has already thrown for missing options.
  private readonly CommitOrderStampSizer _sizer = new(stamperOptions.Value.BatchSize, stamperOptions.Value.DrainBatchSize);
  // Measures each stamp call, which the next call's size answers to (#1327).
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  // The stamper lane (#2910): one direct, unpooled connection named whizbang-<instance>-stamper, opened only for a
  // tenure. Direct, not through a pooler, so no pooler queue delays the ordering of commits. It also works when the
  // DbContext is configured via UseNpgsql(NpgsqlDataSource), where Npgsql strips the credentials from every
  // connection string surface and only a data source can open an authenticated connection.
  private readonly NpgsqlDataSource? _dataSource = stamperDataSource?.DataSource;

  private const string FENCE_SQLSTATE = "WHF01";
  private readonly IDutyElector? _elector = dutyElector;
  private readonly PgRoleElector? _roleElector = dutyElector as PgRoleElector;
  // The most a call should take: half the renewal interval when the stamper is a role, since the holder renews only
  // between calls (#1327).
  private TimeSpan _callBudget => _roleElector is null ? CommitOrderStampBatch.DefaultCallBudget : _roleElector.RenewInterval / 2;
  private readonly SemaphoreSlim _wake = new(initialCount: 1, maxCount: 1);
  private readonly SemaphoreSlim _vacancy = new(initialCount: 0, maxCount: 1);
  private bool _isLeader;
  private int _totalStamped;
  // #3314: a fenced drain still under way when a tenure ended; the next tenure on this instance carries it on.
  private bool _fencedDrainUnfinished;

  /// <summary>True while this instance holds the stamper's role (i.e. is the active stamper).</summary>
  public bool IsLeader => _isLeader;

  /// <summary>Cumulative count of rows this instance has stamped since start.</summary>
  public int TotalStamped => Volatile.Read(ref _totalStamped);

  /// <summary>Fires when this instance is granted the stamper's role and becomes the active stamper.</summary>
  public event Action? OnBecameLeader;

  /// <summary>
  /// Fires when this instance stops being the active stamper: its tenure ended (the role was lost,
  /// handed to a newer instance, or refused by the fence) or the worker is stopping. The role has
  /// already been released when it fires.
  /// </summary>
  public event Action? OnStoppedLeading;

  /// <summary>Fires after each <c>stamp_pending_commit_sequences</c> call with the count stamped this call.</summary>
  public event Action<int>? OnStampCompleted;

  /// <summary>
  /// Fires when a stamp call timed out, with the batch size the next call will ask for (#1217). The leader keeps the
  /// role and retries at once with that size.
  /// </summary>
  public event Action<int>? OnStampTimedOut;

  /// <summary>
  /// Fires when a full stamp call took longer than the call budget, with the smaller batch size the next call will
  /// ask for (#1327). A call holds the role row for as long as it runs and the holder renews its lease only between
  /// calls, so the batch is sized by time as well as by rows.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence#batch-size</docs>
  public event Action<int>? OnStampRanLong;

  /// <summary>
  /// Fires when a wake found nothing unstamped and the stamp was not run.
  /// </summary>
  /// <remarks>
  /// The stamp used to run on every wake whether or not anything was unstamped, and its eligibility
  /// query then sorted every unstamped row before taking a batch: about half a core per busy database
  /// on the backstop tick under a bulk load. The stamp now walks an index of eligible rows and stops at
  /// its batch (migrations 197 and 205), and the partial-index existence probe still decides whether it
  /// runs at all.
  /// </remarks>
  public event Action? OnStampSkipped;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgCommitOrderStamperWorkerCoverageTests.cs:ExecuteAsync_WithNoConnectionStringAndNoDataSource_SaysSoAndEndsWithoutElectingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgCommitOrderStamperWorkerCoverageTests.cs:ExecuteAsync_WithNoDutyElector_SaysSoAndEndsWithoutLeadingAsync</tests>
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_stamperOptions.DisableStamper) {
      LogDisabled(_logger);
      return;
    }

    // The leader loop calls stamp_pending_commit_sequences — a function the migration defines.
    // The host starts this worker at Accept commands (#1636), after the migration.

    var resolution = NotificationConnectionStringResolver.Resolve(
      _notificationOptions, _configuration, _connectionStringFallback, Whizbang.Core.Configuration.ConnectionRole.Stamper).WithAppliedSearchPath();
    // Prefer a DI-registered NpgsqlDataSource: when the DbContext is configured
    // via UseNpgsql(NpgsqlDataSource), neither the connection string nor the
    // data source's public ConnectionString carry the password (Npgsql strips
    // them eagerly), so the only way to authenticate is to ask the data source
    // to open the connection itself.
    if (resolution.ConnectionString is null && _dataSource is null) {
      LogDisabledNoConnection(_logger);
      return;
    }
    // #2044: one way to hold a duty. Without an elector there is no role to hold, and no lock to fall back to.
    if (_elector is not { IsConfigured: true } elector) {
      LogNoDutyElector(_logger);
      return;
    }

    var keyForDiagnostics = _notificationOptions.ConnectionStringKey ?? "(unset)";
    var effectiveSource = _dataSource is not null
      ? NotificationConnectionStringResolver.ResolutionSource.DbContextFallback
      : resolution.Source;
    LogStarted(_logger, effectiveSource, keyForDiagnostics);

    // Production triage: Azure SCRAM-SHA-256 failures look identical regardless of which
    // resolution branch produced the password-less string. Log the source + which
    // credential markers we DID get, so operators can tell at a glance whether the
    // problem is:
    //   - config (the configured ConnectionStrings:<key>{-direct} entry lacks a password)
    //   - fallback (DbContext path returned a password-less string — e.g., Whizbang
    //     version pre-dates the RelationalOptionsExtension fix, or the DbContext was
    //     configured with NpgsqlDataSource which doesn't expose the original string)
    //   - explicit option (WhizbangNotificationOptions.DirectConnectionString missing password)
    var (HasUsername, HasSecret) = ConnectionStringCredentialMarkerSummary.Summarize(resolution.ConnectionString);
    LogConnectionDiagnostics(_logger, resolution.Source, keyForDiagnostics, HasUsername, HasSecret);

    // #2046: hear commits and the role's release on the signal bus for the entire worker lifetime. Even when this pod
    // is not the leader, the commit wake is harmless: the wake semaphore saturates at maxCount of 1 and the stamping
    // loop never starts. When this pod is the leader, the wake fires sub-millisecond on each committed event.
    using var wakes = ListenForWakes();

    // Snap-to-floor on gate-flip: when the gate transitions to false, the relaxed
    // cadence is no longer safe (NOTIFY may not arrive), so wake immediately and
    // let the next loop iteration recompute the effective interval. When the gate
    // flips back to true, wake too — if we were mid-sleep in floor cadence, the
    // next iteration picks up the relaxed cadence right away.
    void handleGateChange(bool _) => Wake();
    if (_notifySignalingGate is not null) {
      _notifySignalingGate.OnAvailabilityChanged += handleGateChange;
    }

    try {
      await _runAsRoleHolderAsync(elector, resolution, stoppingToken);
    } finally {
      if (_notifySignalingGate is not null) {
        _notifySignalingGate.OnAvailabilityChanged -= handleGateChange;
      }
    }

    LogStopped(_logger);
  }

  /// <summary>
  /// The stamping loop while this instance leads. It returns at shutdown, when the grant is lost, when
  /// a newer-version instance asked for the role (after the stamp in progress), or when a stamp is
  /// refused by the epoch fence; and it wakes at least once per renew interval, because its own
  /// verification is what renews the lease.
  /// </summary>
  private async Task _stampWhileLeaderAsync(NpgsqlConnection conn, IDutyGrant grant, CancellationToken stoppingToken) {
    // #3314: a tenure begins by looking for pending work instead of waiting for a wake. Only the first tenure has a wake
    // waiting for it; a later one (the role was lost, or an iteration failed) would otherwise leave rows the last tenure
    // found fenced unstamped until the next commit wake or the poll. Nothing pending costs one probe of the unstamped
    // partial index. A fenced drain the last tenure left unfinished goes on: its rows' commit-time doorbells were spent
    // before they were visible, so this tenure's stamps of them ring the owners as the last one's would have.
    var skipWakeWait = true;
    var fencedDrain = _fencedDrainUnfinished;
    while (!stoppingToken.IsCancellationRequested) {
      if (!await _stillLeadsAsync(grant, stoppingToken)) {
        return;
      }
      // Wait for NOTIFY-fired wake OR polling-interval timeout. Either path fires
      // the same stamp. Skipped when the previous iteration left known work behind
      // (mid-drain or fenced) — pending work never waits on an external wake.
      if (!skipWakeWait) {
        // Returning to wake-waiting ends any fenced-drain episode: subsequent stamps
        // are steady-state again and must not ring the make-up doorbell.
        fencedDrain = false;
        _fencedDrainUnfinished = false;
        await _waitForWakeAsync(stoppingToken);
      }
      skipWakeWait = false;

      // Nothing unstamped, nothing to sort: the probe hits the partial index and costs
      // nothing, the stamp's eligibility CTE orders every unstamped row and does not.
      if (!await _hasPendingUnstampedAsync(conn, stoppingToken)) {
        OnStampSkipped?.Invoke();
        continue;
      }

      int stamped;
      var started = _time.GetTimestamp();
      try {
        stamped = await _stampOnceAsync(conn, notifyOwners: fencedDrain, grant, stoppingToken);
      } catch (PostgresException ex) when (ex.SqlState == FENCE_SQLSTATE) {
        // The database refused this holder's epoch: another instance holds the role now.
        LogFenced(_logger);
        return;
      } catch (Exception ex) when (IsTimeout(ex)) {
        // #1217: retry at once, still leading: giving up the lock would come back with the same size.
        _backOffAfterTimeout();
        skipWakeWait = true;
        continue;
      }
      _ = Interlocked.Add(ref _totalStamped, stamped);
      OnStampCompleted?.Invoke(stamped);
      _resizeAfter(stamped, _time.GetElapsedTime(started));

      if (stamped > 0) {
        // A full batch may have left more behind — drain immediately instead of
        // waiting for another wake.
        skipWakeWait = true;
      } else if (await _hasPendingUnstampedAsync(conn, stoppingToken)) {
        // Fenced: unstamped rows exist but an in-flight same-database transaction
        // holds the ordering fence, so this wake stamped nothing. The rows' own
        // committing wake has already fired and will not repeat — without this
        // retry they would sit invisible to perspective fetches until the next
        // external backstop tick. Keep re-stamping on the tight interval until
        // the fence clears and the pending set drains — and have those stamps ring
        // the owners' make-up doorbell (the commit-time doorbell was consumed by a
        // pre-visibility claim; nothing else re-wakes the appliers).
        fencedDrain = true;
        _fencedDrainUnfinished = true;
        await Task.Delay(_stamperOptions.FencedRetryInterval, stoppingToken);
        skipWakeWait = true;
      }
    }
  }

  /// <summary>
  /// Waits for a NOTIFY-fired wake or the polling interval. Under role assignment the wait is capped at the
  /// renew interval, because this loop's own verification is what renews the lease.
  /// </summary>
  private async Task _waitForWakeAsync(CancellationToken stoppingToken) {
    var effectiveInterval = ComputeEffectivePollingInterval(_stamperOptions, _notifySignalingGate?.IsAvailable);
    if (_roleElector is not null && effectiveInterval > _roleElector.RenewInterval) {
      effectiveInterval = _roleElector.RenewInterval;
    }
    _ = await _wake.WaitAsync(effectiveInterval, stoppingToken);
  }

  /// <summary>
  /// Verifies the role before each iteration, which renews its lease from this loop; a lost grant
  /// or a drain request ends the tenure.
  /// </summary>
  private async Task<bool> _stillLeadsAsync(IDutyGrant grant, CancellationToken stoppingToken) {
    if (!await grant.VerifyStillHeldAsync(stoppingToken)) {
      LogRoleLost(_logger);
      return false;
    }
    if (grant.DrainRequested) {
      LogRoleDrained(_logger);
      return false;
    }
    return true;
  }

  /// <summary>
  /// Leadership as a role: vote, stamp while held, release, and vote again. A non-holder waits for
  /// the retry interval or for the role's release to be announced, whichever comes first.
  /// </summary>
  private async Task _runAsRoleHolderAsync(
      IDutyElector elector, NotificationConnectionStringResolver.Resolution resolution, CancellationToken stoppingToken) {
    while (!stoppingToken.IsCancellationRequested) {
      try {
        var attempt = await elector.TryAcquireAsync(CommitOrderStamperOptions.ROLE, stoppingToken);
        if (attempt.Grant is { } grant) {
          await _leadAsRoleHolderAsync(grant, resolution, stoppingToken);
        }
        _ = await _vacancy.WaitAsync(_stamperOptions.LeaderElectionRetry, stoppingToken);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        LogIterationError(_logger, ex.Message, resolution.Source, _notificationOptions.ConnectionStringKey ?? "(unset)");
        try { await _vacancy.WaitAsync(_stamperOptions.LeaderElectionRetry, stoppingToken); } catch (OperationCanceledException) { break; }
      }
    }
  }

  /// <summary>One tenure: stamp on its own connection until it ends, then give the role back.</summary>
  private async Task _leadAsRoleHolderAsync(
      IDutyGrant grant, NotificationConnectionStringResolver.Resolution resolution, CancellationToken stoppingToken) {
    try {
      var conn = _dataSource is not null
        ? await _dataSource.OpenConnectionAsync(stoppingToken)
        : new NpgsqlConnection(resolution.ConnectionString);
      await using (conn) {
        if (_dataSource is null) {
          await conn.OpenAsync(stoppingToken);
        }
        _setLeader(true);
        await _stampWhileLeaderAsync(conn, grant, stoppingToken);
      }
    } finally {
      // The role is given back before this instance reports that it stopped leading, so whoever
      // hears that can win the role at once.
      await grant.DisposeAsync();
      _setLeader(false);
    }
  }

  /// <summary>
  /// Subscribes the stamper's two wakes on the signal bus (#2046): a commit wakes the stamping loop, and a release of the
  /// stamper's role (and only that role) frees a waiting non-holder to vote at once. Dispose to stop listening.
  /// </summary>
  /// <returns>The subscriptions, released together.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgCommitOrderStamperWorkerCoverageTests.cs:TheBus_WakesTheStamperOnACommit_AndAWaiterOnItsRolesReleaseAsync</tests>
  internal IDisposable ListenForWakes() => new Wakes(
    _signalBus.Subscribe<RowsCommittedSignal>(_ => {
      Wake();
      return ValueTask.CompletedTask;
    }),
    _signalBus.Subscribe<RoleReleasedSignal>(_onRoleReleased));

  private ValueTask _onRoleReleased(RoleReleasedSignal released) {
    // A release can be heard twice (the notification, then the durable log's replay) and from two threads (the
    // notify loop and the tail), so a vacancy already pending absorbs it rather than overflowing the semaphore.
    if (string.Equals(released.Role, CommitOrderStamperOptions.ROLE, StringComparison.Ordinal)) {
      try {
        _ = _vacancy.Release();
      } catch (SemaphoreFullException) {
        // A vacancy is already pending; the waiter votes once for both.
      }
    }
    return ValueTask.CompletedTask;
  }

  /// <summary>The wake semaphore, for tests that observe what a signal woke.</summary>
  internal SemaphoreSlim PendingWakes => _wake;

  /// <summary>The vacancy semaphore a non-holder waits on, for tests that observe what a release freed.</summary>
  internal SemaphoreSlim Vacancies => _vacancy;

  private sealed class Wakes(ISignalSubscription commits, ISignalSubscription releases) : IDisposable {
    public void Dispose() {
      commits.Dispose();
      releases.Dispose();
    }
  }

  /// <summary>
  /// Computes the effective polling interval the wait-loop should use on the next tick.
  /// Returns <see cref="CommitOrderStamperOptions.PollingInterval"/> when the NOTIFY gate
  /// is unavailable (or not wired) — that's the "correctness floor" cadence. Returns
  /// <see cref="CommitOrderStamperOptions.NotifyHealthyPollingInterval"/> when the gate
  /// reports healthy AND the relaxed value is strictly greater than the floor; otherwise
  /// falls back to the floor.
  /// </summary>
  /// <remarks>
  /// Pure function so it's trivially unit-testable without spinning up the worker.
  /// Extracted as <c>internal static</c> so test assemblies can call it directly via
  /// <c>InternalsVisibleTo</c>.
  /// </remarks>
  internal static TimeSpan ComputeEffectivePollingInterval(
      CommitOrderStamperOptions options,
      bool? gateIsAvailable) {
    ArgumentNullException.ThrowIfNull(options);
    // Gate broken (false) or not wired (null) → floor cadence. Missed NOTIFY recovery
    // is the dominant failure mode; the poll must stay tight.
    if (gateIsAvailable != true) {
      return options.PollingInterval;
    }
    // Gate healthy AND relaxed value strictly greater than floor → use relaxed.
    // The "strictly greater" guard handles operator misconfiguration where
    // NotifyHealthyPollingInterval is set below the floor — the knob only relaxes,
    // never tightens.
#pragma warning disable CS0618 // Honoring the Slice 1 knob for backward compat until the stamper backstop loop retires in a follow-up slice.
    var relaxed = options.NotifyHealthyPollingInterval;
#pragma warning restore CS0618
    if (relaxed > options.PollingInterval) {
      return relaxed.Value;
    }
    return options.PollingInterval;
  }

  /// <summary>
  /// Fires the wake semaphore from the shared-conn dispatch path. Called by
  /// the bus's <see cref="RowsCommittedSignal"/> on every committed
  /// notification. Idempotent saturation — overlapping NOTIFYs collapse to a single
  /// pending wake.
  /// </summary>
  internal void Wake() {
    try {
      _ = _wake.Release();
    } catch (SemaphoreFullException) {
      // Already a wake pending — fine, the loop will pick up both at once.
    }
  }

  private async Task<int> _stampOnceAsync(NpgsqlConnection conn, bool notifyOwners, IDutyGrant grant, CancellationToken ct) {
    // notifyOwners: TRUE only on the fenced-retry drain — the one case where the rows'
    // commit-time doorbell was provably consumed before they became visible, so the stamp
    // must ring the make-up doorbell (migration 118). Steady-state stamps pass FALSE and
    // keep the pre-117 doorbell rate: per-batch rings herd every owner's wake loops during
    // bulk stamping (startup backlogs, imports) and starve tightly-pooled hosts.
    int stamped;
    // A role holder's stamp is fenced: the epoch check and the stamp commit together, so a
    // holder that lost the role cannot stamp (#966, requirement 1).
    await using (var tx = await conn.BeginTransactionAsync(ct)) {
      await PgRoleElector.AssertEpochAsync(conn, grant, ct);
      await using var cmd = new WhizbangNpgsqlCommand("SELECT stamp_pending_commit_sequences(@bs, @notify)", conn);
      cmd.Parameters.AddWithValue("bs", _sizer.Size);
      cmd.Parameters.AddWithValue("notify", notifyOwners);
      var result = await cmd.ExecuteScalarAsync(ct);
      stamped = Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
      await tx.CommitAsync(ct);
    }
    if (notifyOwners && stamped > 0) {
      // #720: the make-up doorbells were queued inside the stamp's transaction; ring them after it commits.
      await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, _logger, ct);
    }
    return stamped;
  }

  /// <summary>
  /// Cheap fenced-work probe — hits the idx_event_store_unstamped partial index. Same
  /// unqualified addressing as <see cref="_stampOnceAsync"/> (search_path-resolved).
  /// </summary>
  private static async Task<bool> _hasPendingUnstampedAsync(NpgsqlConnection conn, CancellationToken ct) {
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT EXISTS(SELECT 1 FROM wh_event_store WHERE commit_sequence IS NULL)", conn);
    var result = await cmd.ExecuteScalarAsync(ct);
    return ScalarResult.IsTrue(result);
  }

  private void _setLeader(bool isLeader) {
    if (_isLeader == isLeader) { return; }
    _isLeader = isLeader;
    if (isLeader) {
      LogBecameLeader(_logger);
      OnBecameLeader?.Invoke();
    } else {
      LogReleasedLeader(_logger);
      OnStoppedLeading?.Invoke();
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker disabled by DisableStamper=true")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker disabled — no connection string resolved (set WhizbangNotificationOptions.ConnectionStringKey or DirectConnectionString)")]
  static partial void LogDisabledNoConnection(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker started with connection from {Source} for key '{ConnectionStringKey}'")]
  static partial void LogStarted(ILogger logger, NotificationConnectionStringResolver.ResolutionSource source, string connectionStringKey);

  [LoggerMessage(EventId = 20, Level = LogLevel.Warning,
    Message = "PgCommitOrderStamperWorker has no duty elector, so it cannot hold the stamper's role and does not stamp. "
      + "Register the Postgres notification services (AddWhizbangPostgresNotifications), which register the role elector")]
  static partial void LogNoDutyElector(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker became leader — actively stamping")]
  static partial void LogBecameLeader(ILogger logger);

  [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker released leader role")]
  static partial void LogReleasedLeader(ILogger logger);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker iteration failed: {Reason}. Resolved connection from {ResolutionSource} for key '{ConnectionStringKey}'. " +
    "The stamper votes for its role and stamps in single transactions, so a pooled connection serves it; check that the connection is reachable and its credentials are valid. It votes again after its retry interval.")]
  static partial void LogIterationError(ILogger logger, string reason, NotificationConnectionStringResolver.ResolutionSource resolutionSource, string connectionStringKey);

  [LoggerMessage(EventId = 7, Level = LogLevel.Information,
    Message = "PgCommitOrderStamperWorker connection diagnostics — Source={Source}, key='{ConnectionStringKey}', has user-id marker={HasUsername}, has secret marker={HasSecret}. If HasSecret=false and Azure rejects with SCRAM-SHA-256, the resolved string is missing a credential — check ConnectionStrings:{ConnectionStringKey}(-direct) config or upgrade Whizbang for the RelationalOptionsExtension fallback fix.")]
  static partial void LogConnectionDiagnostics(
    ILogger logger,
    NotificationConnectionStringResolver.ResolutionSource source,
    string connectionStringKey,
    bool hasUsername,
    bool hasSecret);

  [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker lost the stamper role; voting again")]
  static partial void LogRoleLost(ILogger logger);

  [LoggerMessage(EventId = 16, Level = LogLevel.Information, Message = "PgCommitOrderStamperWorker released the stamper role to a newer-version instance that asked for it")]
  static partial void LogRoleDrained(ILogger logger);

  /// <summary>
  /// Halves the batch after a call that timed out (#1217); it grows again only after a call well inside the budget (#1786).
  /// </summary>
  /// <remarks>
  /// A canceled call rolled back everything it did, so the same size can never succeed: one stamper repeated a 30 s
  /// timeout for ten hours after an import had grown its batch, because the size changed only after a call returned.
  /// </remarks>
  private void _backOffAfterTimeout() {
    var timedOutAt = _sizer.Size;
    _sizer.AfterTimeout();
    LogStampTimedOut(_logger, timedOutAt, _sizer.Size);
    OnStampTimedOut?.Invoke(_sizer.Size);
  }

  /// <summary>
  /// Sizes the next call from the count this one returned rather than from a count of what is left: a probe for the
  /// backlog size would be another read of the set a stamp exists to avoid reading. How long the call took bounds the
  /// size too (#1327), and a halving that stopped making calls cheaper stops the shrinking (#1786): see
  /// <see cref="CommitOrderStampSizer"/>.
  /// </summary>
  private void _resizeAfter(int stamped, TimeSpan took) {
    var asked = _sizer.Size;
    var budget = _callBudget;
    _sizer.AfterCall(stamped, took, budget);
    if (stamped >= asked && took > budget) {
      // #1327: a full call that ran long is answered by the next call's size; say what ran long and what comes next.
      LogStampRanLong(_logger, asked, took.TotalMilliseconds, budget.TotalMilliseconds, _sizer.Size);
      OnStampRanLong?.Invoke(_sizer.Size);
    }
  }

  /// <summary>
  /// Whether a stamp call failed because it ran out of time: the client's command timeout (Npgsql cancels the
  /// statement and reports a <see cref="TimeoutException"/>) or the server's statement timeout (57014).
  /// </summary>
  internal static bool IsTimeout(Exception ex) =>
    ex is NpgsqlException { InnerException: TimeoutException }
      || ex is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled };

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker: a stamp of {TimedOutAt} rows timed out and stamped nothing; the next asks for {NextBatch}")]
  private static partial void LogStampTimedOut(ILogger logger, int timedOutAt, int nextBatch);

  [LoggerMessage(EventId = 19, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker: a stamp of {Asked} rows took {TookMs:F0} ms, past the {BudgetMs:F0} ms call budget; the next asks for {NextBatch}")]
  private static partial void LogStampRanLong(ILogger logger, int asked, double tookMs, double budgetMs, int nextBatch);

  [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "PgCommitOrderStamperWorker: the epoch fence refused a stamp; another instance holds the stamper role")]
  static partial void LogFenced(ILogger logger);
}
