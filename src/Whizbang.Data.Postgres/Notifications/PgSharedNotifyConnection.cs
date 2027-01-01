// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Configuration;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Per-pod singleton that owns THE direct Postgres connection used for all LISTEN/NOTIFY
/// signaling. Implements both <see cref="ISharedNotifyConnection"/> (subscribe API for
/// per-channel consumers) and <see cref="INotifySignalingGate"/> (the killswitch read by
/// <c>ClaimWorker</c> + the per-listener subscribers).
/// </summary>
/// <remarks>
/// <para>
/// Slice 33.1 ships the connection lifecycle + subscription registry. The self-test probe
/// (slice 33.2) and notification dispatch loop (slice 33.3) are intentionally NOT in this
/// file yet — that's why <c>IsAvailable</c> at this stage tracks "the shared connection is
/// open" and not "the probe most recently round-tripped." The probe-aware availability lands
/// in 33.2; until then, <c>IsAvailable</c> is the optimistic floor we publish for downstream
/// consumers to begin to build against.
/// </para>
/// <para>
/// Pre-slice-33 design opened one direct conn per listener (work signals, commit-order
/// stamping, app signals → 3 per pod). With horizontal scaling that's a real load on the
/// Postgres <c>max_connections</c> budget on top of pgbouncer-pooled traffic. This singleton
/// is the connection-count collapse: one direct conn per pod regardless of how many
/// <see cref="INotifySubscription"/>s register.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public sealed partial class PgSharedNotifyConnection(
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  ILogger<PgSharedNotifyConnection>? logger = null,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  TimeProvider? timeProvider = null,
  INotificationDataSource? notificationDataSource = null,
  NotifyMetrics? metrics = null
) : BackgroundService, ISharedNotifyConnection, INotifySignalingGate, Whizbang.Core.Workers.IInstanceAliveLockSource,
    Whizbang.Core.Workers.IInstanceConnectionModeSource {
  private readonly WhizbangNotificationOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider ?? throw new ArgumentNullException(nameof(instanceProvider));
  private readonly INotificationConnectionStringFallback? _connectionStringFallback = connectionStringFallback;
  private readonly ILogger<PgSharedNotifyConnection> _logger = logger ?? NullLogger<PgSharedNotifyConnection>.Instance;
  private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
  private readonly NotifyMetrics? _metrics = metrics;
  // Opt-in via INotificationDataSource (not bare NpgsqlDataSource — that
  // would catch EF Core's own data source and exhaust its small pool).
  // Only path that works under UseNpgsql(NpgsqlDataSource) since Npgsql strips
  // credentials from every public ConnectionString surface.
  private readonly NpgsqlDataSource? _dataSource = notificationDataSource?.DataSource;

  private readonly NotifySubscriptionRegistry _registry = new();
  private readonly Lock _connectionGate = new();
  private readonly Lock _availabilityGate = new();
  private readonly HashSet<string> _listenedChannels = new(StringComparer.Ordinal);
  // Per-channel signal completed once a LISTEN for the channel has actually been issued on the
  // shared connection (Subscribe only registers intent; the dispatch loop issues LISTEN later).
  // Reset on UNLISTEN so a re-subscribe awaits the new LISTEN rather than a stale completion.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _channelListenedSignals =
    new(StringComparer.Ordinal);
  private NpgsqlConnection? _connection;
  // Slice 33.3 — Subscribe wakes the dispatch loop by cancelling this CTS so the next
  // iteration can issue LISTEN for the newly-registered channel. The dispatch loop holds
  // the shared conn via WaitAsync, so we can't issue LISTEN from Subscribe directly —
  // NpgsqlConnection isn't thread-safe and a concurrent command would throw.
  private CancellationTokenSource? _resyncSignal;
  // Latches a resync request so it survives the window where _resyncSignal is null — see
  // _signalResync. Drained by the dispatch loop before every wait.
  private int _resyncPending;
  private bool _isAvailable;
  private bool _aliveLockHeld;
  // #1636: the connection opened before the alive-lock function existed, so the claim is made on a later keepalive.
  private volatile bool _aliveLockAwaitsSchema;
  // #2291: when the dispatch loop's next keepalive is due. Set when the connection comes up and moved on by a
  // keepalive or a message from the server; read and written only by the dispatch loop.
  private DateTimeOffset _keepaliveDueAt;
  private bool _hasDedicatedConnection;
  private DateTimeOffset? _lastVerifiedAt;
  private DateTimeOffset? _lastFailureAt;
  private string? _lastFailureReason;

  /// <summary>
  /// True when this connection holds the session-level alive-lock claimed at open, and the connection is one of its
  /// own (<see cref="ConnectionMode"/> is direct). Registered as the instance's
  /// <see cref="Whizbang.Core.Workers.IInstanceAliveLockSource"/> (#1286): the heartbeat beats on its slow cadence while
  /// this is true, and its peers judge the instance by the lock instead of the heartbeat's age.
  /// </summary>
  /// <remarks>
  /// Behind the pooled fallback the lock may still be taken, but on a pooled session its peers cannot attribute to
  /// this instance, and a pooled instance is judged by its heartbeat alone. Reporting it held there would put a pooled
  /// instance on the slow cadence and let its peers count it out between beats, so it is never reported.
  /// </remarks>
  /// <docs>fundamentals/workers/instance-liveness</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockSourcePostgresTests.cs:OnADirectConnection_TheLockIsHeld_AndReportedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockSourcePostgresTests.cs:BehindThePooledFallback_NoLockIsReported_WhateverTheSessionTookAsync</tests>
  public bool IsAliveLockHeld {
    get {
      lock (_connectionGate) {
        return _aliveLockHeld && _isAvailable && Volatile.Read(ref _hasDedicatedConnection);
      }
    }
  }

  /// <summary>
  /// Direct once this connection has resolved a direct connection string (or a dedicated data source) rather than the
  /// pooled fallback: the instance then registers its connection mode as direct, and the partition assigner treats its
  /// alive-lock as authoritative (#1254). Pooled while it has not started, when signaling is off, and behind the pooled
  /// fallback.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PartitionAssignerWorkerPostgresTests.cs:SharedConnection_OnADirectConnection_ReportsTheDirectModeAsync</tests>
  public Whizbang.Core.Workers.InstanceConnectionMode ConnectionMode => Volatile.Read(ref _hasDedicatedConnection)
    ? Whizbang.Core.Workers.InstanceConnectionMode.Direct
    : Whizbang.Core.Workers.InstanceConnectionMode.Pooled;

  /// <summary>
  /// Computes the <c>application_name</c> the per-pod LISTEN connection sets on its
  /// Npgsql connection string. Format: <c>whizbang-&lt;instance_id&gt;</c>. The format is
  /// stable across pod restarts (instance_id is regenerated on restart, so the
  /// resulting application_name changes — that's intentional: pg_stat_activity's row
  /// for the old pod's connection vanishes when the connection closes, and the new
  /// pod registers under its own name).
  /// </summary>
  /// <remarks>
  /// Slice 2 of zero-idle-polling — the <c>wh_live_instances</c> view (migration 052)
  /// joins <c>wh_service_instances</c> against <c>pg_stat_activity</c> on exactly this
  /// format, so the helper is the single source of truth for the format on both sides.
  /// Tested directly in <c>PgSharedNotifyConnectionApplicationNameTests</c>.
  /// </remarks>
  internal static string ComputeApplicationName(Guid instanceId) {
    // 'whizbang-' (9 chars) + 36-char dash-separated lowercase GUID = 45 chars,
    // well within Postgres NAMEDATALEN-1 = 63 limit. The 'D' format specifier
    // matches the lowercased dash-separated form pg_stat_activity reports back.
    return $"whizbang-{instanceId:D}";
  }

  /// <inheritdoc />
  public bool IsAvailable => _isAvailable;
  /// <inheritdoc />
  public DateTimeOffset? LastVerifiedAt => _lastVerifiedAt;
  /// <inheritdoc />
  public DateTimeOffset? LastFailureAt => _lastFailureAt;
  /// <inheritdoc />
  public string? LastFailureReason => _lastFailureReason;
  /// <inheritdoc />
  public event Action<bool>? OnAvailabilityChanged;

  /// <inheritdoc />
  /// <remarks>
  /// Slice 33.2 — opens an ephemeral connection, issues <c>LISTEN</c> on a single-use
  /// self-test channel, emits <c>pg_notify</c> via a second ephemeral connection, and waits
  /// up to <see cref="WhizbangNotificationOptions.SelfTestTimeout"/> for the notification.
  /// Updates <see cref="IsAvailable"/> based on the result. Runs INDEPENDENTLY of the
  /// BackgroundService's main loop so ops can force a re-test ("we just fixed the network")
  /// without waiting for the periodic reprobe schedule.
  /// </remarks>
  public async Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    var resolution = NotificationConnectionStringResolver.Resolve(
      _options, _configuration, _connectionStringFallback, ConnectionRole.Signal).WithAppliedSearchPath();
    if (resolution.ConnectionString is null && _dataSource is null) {
      MarkUnavailable("no connection string resolvable");
      return false;
    }
    try {
      // Prefer the DI-registered NpgsqlDataSource — only path that survives
      // UseNpgsql(NpgsqlDataSource) configurations where Npgsql has stripped
      // credentials from every public ConnectionString surface.
      await using var conn = _dataSource is not null
        ? await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false)
        : new NpgsqlConnection(resolution.ConnectionString);
      if (_dataSource is null) {
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
      }
      // Pass the original resolved string (not conn.ConnectionString — Npgsql strips the
      // password from that after Open for security, so a second connection built from it
      // can't authenticate). When the data source path is used the probe doesn't open a
      // second connection itself, so this argument is unused.
      var ok = await RunProbeAsync(conn, resolution.ConnectionString ?? string.Empty, cancellationToken).ConfigureAwait(false);
      if (ok) {
        MarkAvailable();
      } else {
        MarkUnavailable("ProbeNowAsync round-trip failed");
      }
      return ok;
    } catch (Exception ex) {
      MarkUnavailable(ProbeFailureReason(ex, cancellationToken));
      return false;
    }
  }

  /// <summary>
  /// The reason a forced probe that threw is recorded with: a cancellation the caller did not ask for
  /// is named a timeout, and anything else, including the caller's own cancellation, by its message.
  /// </summary>
  /// <param name="ex">What ended the probe.</param>
  /// <param name="callerToken">The token the caller handed the probe.</param>
  /// <returns>The failure reason to record.</returns>
  /// <remarks>
  /// Its own method so both names can be pinned. The probe's own self-test window is caught inside
  /// <see cref="RunProbeAsync"/>, so a cancellation reaching here unasked comes from the driver, which
  /// no live connection can be made to raise on demand; the caller's cancellation must still never be
  /// reported as a slow database.
  /// </remarks>
  internal static string ProbeFailureReason(Exception ex, CancellationToken callerToken) =>
    ex is OperationCanceledException && !callerToken.IsCancellationRequested
      ? "ProbeNowAsync timed out"
      : ex.Message;

  /// <summary>
  /// Performs the LISTEN + NOTIFY-via-second-conn + wait-with-timeout round-trip. Returns
  /// <c>true</c> when the notification arrived within <see cref="WhizbangNotificationOptions.SelfTestTimeout"/>.
  /// Caller is responsible for updating <see cref="IsAvailable"/> based on the result.
  /// </summary>
  /// <param name="conn">The LISTENing connection (kept open across the probe).</param>
  /// <param name="connectionString">Original resolved connection string. The NOTIFY side opens a fresh
  /// connection from this — must be the original (with credentials) because Npgsql strips the
  /// password from <see cref="NpgsqlConnection.ConnectionString"/> after Open for security.</param>
  /// <param name="ct">Caller cancellation.</param>
  /// <remarks>
  /// Internal rather than private so the cleanup contract can be driven deterministically: the
  /// <c>UNLISTEN</c> in the finally is best-effort, and whether it swallows the failure that
  /// actually ended the probe is only observable by handing this a connection that cannot run
  /// either statement. Nothing about a live connection can be made to fail one and not the other.
  /// </remarks>
  internal async Task<bool> RunProbeAsync(NpgsqlConnection conn, string connectionString, CancellationToken ct) {
    // Nonce uses 8 hex chars of a fresh UUIDv7 — plenty of entropy for a 2 s self-test
    // window while keeping the channel name short. Per `feedback_use_trackedguid`.
    var nonce = global::Whizbang.Core.ValueObjects.TrackedGuid.New().Value.ToString("N")[..12];
    var channelName = $"wh_selftest_{_instanceProvider.InstanceId:N}_{nonce}";
    var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    void Handler(object? sender, NpgsqlNotificationEventArgs e) {
      if (string.Equals(e.Channel, channelName, StringComparison.Ordinal)) {
        signal.TrySetResult();
      }
    }

    conn.Notification += Handler;
    try {
      await using (var listenCmd = WhizbangNpgsqlCommand.Unattributed(conn, $"LISTEN \"{channelName}\"")) {
        await listenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
      }

      // Emit NOTIFY on a separate connection. Postgres's LISTENing backend doesn't observe
      // its own pre-commit NOTIFY on the same backend (would require the emitting tx to
      // commit first, which is a chicken-and-egg for a long-lived LISTEN session). The
      // original connection string carries credentials; conn.ConnectionString strips the
      // password after Open and would fail SASL/SCRAM auth — so use the data source
      // when present (the only path that survives UseNpgsql(NpgsqlDataSource)).
      await using (var notifyConn = _dataSource is not null
          ? await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false)
          : new NpgsqlConnection(connectionString)) {
        if (_dataSource is null) {
          await notifyConn.OpenAsync(ct).ConfigureAwait(false);
        }
        await using var notifyCmd = WhizbangNpgsqlCommand.Unattributed(notifyConn, "SELECT pg_notify(@channel, 'ping')");
        notifyCmd.Parameters.AddWithValue("@channel", channelName);
        _ = await notifyCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
      }

      // Drive WaitAsync so Npgsql delivers the notification to our handler, within SelfTestTimeout.
      //
      // WaitAsync returns as soon as ANY async message arrives — that includes the
      // notification we expect, but also backend chatter (NoticeResponse, ParameterStatus,
      // etc.) that fires between LISTEN and our NOTIFY. We must loop until either our
      // specific signal arrives (handler set the TCS) or the timeout fires.
      //
      // #2138: each wait is bounded by what is left of SelfTestTimeout as a timeout Npgsql arms on the read, never by
      // a token cancel. Npgsql can discard a cancel that lands as the wait enters its read (#2150, #2155), and a probe
      // whose notification had not arrived then sat on the idle socket for good: the loop never reached its retry.
      var deadline = _timeProvider.GetUtcNow() + _options.SelfTestTimeout;
      while (!signal.Task.IsCompletedSuccessfully) {
        var remaining = deadline - _timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero) {
          break;
        }
        // Whole milliseconds, rounded up: Npgsql reads a timeout of zero milliseconds as no timeout at all.
        var timeout = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
        if (!await ProbeWaitAsync(conn, timeout, ct).ConfigureAwait(false)) {
          break;
        }
      }
      return signal.Task.IsCompletedSuccessfully;
    } finally {
      conn.Notification -= Handler;
      try {
        await using var unlistenCmd = WhizbangNpgsqlCommand.Unattributed(conn, $"UNLISTEN \"{channelName}\"");
        await unlistenCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
      } catch {
        // Best-effort cleanup; if UNLISTEN fails the channel goes away with the conn anyway.
      }
    }
  }

  /// <inheritdoc />
  public IDisposable Subscribe(INotifySubscription subscription) {
    ArgumentNullException.ThrowIfNull(subscription);
    var wasFirst = _registry.Add(subscription);
    if (wasFirst) {
      _signalResync();
    }
    return new SubscriptionHandle(this, subscription);
  }

  /// <summary>
  /// Completes once a <c>LISTEN</c> for <paramref name="channel"/> has been issued on the shared
  /// connection — i.e. a NOTIFY on that channel will now be delivered to subscribers. Because
  /// <see cref="Subscribe"/> only registers intent and the dispatch loop issues the actual LISTEN
  /// asynchronously, callers that need to observe a notification deterministically (rather than race
  /// the loop) can await this before emitting on the channel.
  /// </summary>
  public Task WaitForChannelListenedAsync(string channel, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(channel);
    return _channelSignal(channel).Task.WaitAsync(cancellationToken);
  }

  private TaskCompletionSource _channelSignal(string channel)
    => _channelListenedSignals.GetOrAdd(channel,
        static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

  /// <summary>
  /// Slice 33.3 — wakes the dispatch loop so it can sync LISTEN/UNLISTEN state with the
  /// registry. NpgsqlConnection isn't thread-safe; issuing LISTEN directly from Subscribe
  /// while the dispatch loop holds the conn via WaitAsync would throw. Instead we cancel
  /// the loop's wait token so it unwinds, calls SyncListensAsync, and resumes WaitAsync.
  /// </summary>
  private void _signalResync() {
    // Latch BEFORE reading the handle. The loop publishes its handle before draining the latch,
    // so the two orderings are both covered: if we latch first the loop drains it and syncs; if
    // the loop drains first, its handle is already published and our Cancel below unwinds it.
    // Without the latch, a request landing while the handle is null — the loop is mid-sync, or
    // running the keepalive ping — is dropped outright and that channel is never listened, so
    // every notification on it is lost for the lifetime of the connection.
    Volatile.Write(ref _resyncPending, 1);
    var cts = Volatile.Read(ref _resyncSignal);
    if (cts is null) {
      return;  // Loop isn't waiting; it will drain the latch before its next wait.
    }
    try {
      cts.Cancel();
    } catch (ObjectDisposedException) {
      // Loop already moved past this iteration; signal is now stale. The fresh iteration
      // will sync from registry state regardless.
    }
  }

  /// <summary>
  /// Issues LISTEN for every channel in the registry not yet covered, and UNLISTEN for any
  /// channel that's covered but no longer in the registry. Idempotent — safe to call
  /// repeatedly. MUST be called from the dispatch loop's stack so it has exclusive access
  /// to the shared conn (no overlapping WaitAsync).
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the UNLISTEN-failed path can be driven: it needs a channel
  /// already listened and a connection that has since gone away, and the dispatch loop reconnects
  /// (clearing the set) the moment it notices the connection died, so the two states never coexist
  /// long enough to be arranged through the loop.
  /// </remarks>
  internal async Task SyncListensAsync(NpgsqlConnection conn, CancellationToken ct) {
    var registryChannels = new HashSet<string>(_registry.AllChannels(), StringComparer.Ordinal);
    // Add channels missing from the live set
    foreach (var channel in registryChannels) {
      if (_listenedChannels.Contains(channel)) {
        continue;
      }
      try {
        await using var listenCmd = WhizbangNpgsqlCommand.Unattributed(conn, $"LISTEN \"{channel}\"");
        await listenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        _listenedChannels.Add(channel);
        LogChannelListened(_logger, channel);
        // The LISTEN is now live — a NOTIFY on this channel will be delivered. Signal any waiter.
        _channelSignal(channel).TrySetResult();
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogListenFailed(_logger, channel, ex);
      }
    }
    // Remove channels that are no longer in registry (last subscriber went away).
    // Iterate over a snapshot — _listenedChannels mutates as we go.
    foreach (var channel in _listenedChannels.ToArray()) {
      if (registryChannels.Contains(channel)) {
        continue;
      }
      try {
        await using var unlistenCmd = WhizbangNpgsqlCommand.Unattributed(conn, $"UNLISTEN \"{channel}\"");
        await unlistenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        _listenedChannels.Remove(channel);
        LogChannelUnlistened(_logger, channel);
        // Drop the listened-signal so a future re-subscribe awaits the new LISTEN, not a stale one.
        _channelListenedSignals.TryRemove(channel, out _);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogUnlistenFailed(_logger, channel, ex);
      }
    }
  }

  /// <inheritdoc />
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Notify-loop runs the full LISTEN connection lifecycle: resolution, connect, re-listen all topics on reconnect, error-then-backoff, channel-dispatch fanout. The branches are tightly coupled to a single connection lifetime that cannot be split without leaking the connection across helpers.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // Deliberately NOT gated on ISchemaReadyGate: LISTEN/NOTIFY and the session advisory
    // alive-lock need no schema, and this connection is the liveness substrate — its
    // application_name is what wh_live_instances joins pg_stat_activity against, and startup
    // stages that run BEFORE Migrate (assess, standby handshake, election) need peers visible.
    if (_options.DisableNotifications || _options.SignalingMode == WorkSignalingMode.Polling) {
      LogDisabledByMode(_logger);
      _emitMode(SignalingModeName.POLLING_ONLY, reason: "SignalingMode=Polling or DisableNotifications=true");
      return;
    }

    // #2917: the signal role reads <key>-signal first, and warns once when it lands on a transaction pooler.
    var resolution = NotificationConnectionStringResolver.Resolve(
      _options, _configuration, _connectionStringFallback, ConnectionRole.Signal, _logger).WithAppliedSearchPath();
    if (resolution.ConnectionString is null && _dataSource is null) {
      if (_options.SignalingMode == WorkSignalingMode.ListenNotify) {
        throw new InvalidOperationException(
          "WorkSignalingMode.ListenNotify is set but no direct connection string could be resolved. " +
          "Configure WhizbangNotificationOptions.ConnectionStringKey or set DirectConnectionString, " +
          "or register an NpgsqlDataSource singleton in DI.");
      }
      LogDisabledNoConnection(_logger);
      _emitMode(SignalingModeName.POLLING_ONLY, reason: "no direct connection string resolved");
      return;
    }

    var keyForDiagnostics = _options.ConnectionStringKey ?? "(unset)";
    LogResolvedConnection(_logger, resolution.Source, keyForDiagnostics);

    // Production triage: log credential markers so operators can tell at a glance
    // whether an Azure SCRAM-SHA-256 disconnect comes from a missing-password
    // resolution vs. a transient network/auth issue. Same diagnostic as
    // PgCommitOrderStamperWorker.
    var (hasUsername, hasSecret) = ConnectionStringCredentialMarkerSummary.Summarize(resolution.ConnectionString);
    LogConnectionDiagnostics(_logger, resolution.Source, keyForDiagnostics, hasUsername, hasSecret);

    // Loud-and-early warning: PooledKeyFallback means we're going through the
    // pgbouncer-pooled connection, which breaks LISTEN/NOTIFY in transaction-
    // pooling mode. Surface this AT STARTUP so operators don't have to wait for
    // the first self-test probe to fail before realizing the misconfiguration.
    if (resolution.Source == NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback) {
      LogPooledFallbackWarning(_logger, keyForDiagnostics);
    } else {
      // #1254: a connection of its own, not through the pooler, so this instance's alive-lock is visible to its
      // peers. Registered as the instance's connection mode.
      Volatile.Write(ref _hasDedicatedConnection, true);
    }

    var connectionString = resolution.ConnectionString;
    // Slice 2 of zero-idle-polling — when we're going to open via the bare
    // connection-string path (no NpgsqlDataSource registered), inject
    // application_name so pg_stat_activity rows are pod-identifiable. The
    // data-source path already gets this stamped at builder time inside
    // PostgresNotificationsServiceCollectionExtensions, so no change needed
    // for that branch.
    var connectionStringWithAppName = string.IsNullOrEmpty(connectionString)
      ? connectionString
      : new NpgsqlConnectionStringBuilder(connectionString) {
        ApplicationName = ComputeApplicationName(_instanceProvider.InstanceId),
      }.ConnectionString;
    var attempt = 0;

    while (!stoppingToken.IsCancellationRequested) {
      try {
        // Prefer NpgsqlDataSource.OpenConnectionAsync — only path that works
        // with UseNpgsql(NpgsqlDataSource) since Npgsql strips credentials
        // from every public ConnectionString surface in that configuration.
        var conn = _dataSource is not null
          ? await _dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false)
          : new NpgsqlConnection(connectionStringWithAppName);
        // Delivers this connection's notifications, and disposes it when the lifetime ends but not
        // under a wait still reading from it: a stop can leave without the wait (see _listenOnceAsync).
        await using var lifetime = new ListenConnectionLifetime(conn, DispatchNotification);
        // Slice 33.3 — attach the persistent dispatch handler BEFORE opening so any
        // notifications that arrive immediately after LISTEN issue are observed. The
        // handler routes by channel name into the subscription registry; the probe's
        // ephemeral handler (slice 33.2) coexists alongside this one — both run, neither
        // interferes (the dispatch handler no-ops on probe channels since they're not
        // in the registry).
        conn.Notification += lifetime.OnNotification;
        if (_dataSource is null) {
          await conn.OpenAsync(stoppingToken).ConfigureAwait(false);
        }

        lock (_connectionGate) {
          _connection = conn;
        }

        // Slice 33.3 — clear the listened-channels tracking on each new conn. The new
        // conn carries no LISTEN state (server-side LISTENs are per-backend-connection),
        // so SyncListensAsync will issue LISTEN for every channel in the registry.
        _listenedChannels.Clear();

        // LISTEN every registered channel atomically with the connection becoming visible to
        // Subscribe(). Order is "LISTEN first, then publish IsAvailable=true" so any consumer
        // reading IsAvailable inside its OnAvailabilityChanged handler can rely on LISTENs
        // already being live.
        await SyncListensAsync(conn, stoppingToken).ConfigureAwait(false);

        // Slice 7b — acquire the session-level alive-lock so peers querying
        // is_instance_alive() / cleanup_stale_instances see this pod as alive via pg_locks
        // (sub-second detection on conn death) without waiting for the heartbeat table.
        await ClaimAliveLockAsync(conn, stoppingToken).ConfigureAwait(false);

        // Slice 33.2 — gate IsAvailable behind a real round-trip probe rather than just
        // "connection opened." Probe failure (timeout, error) means the conn is open but
        // NOTIFYs aren't actually flowing — could be pgbouncer in tx-pooling mode, broken
        // producer SQL, or a network partition affecting NOTIFY traffic. Treat as a failure
        // and recycle the conn so the reprobe path runs after PeriodicReprobeInterval.
        var probeOk = await RunProbeAsync(conn, connectionString ?? string.Empty, stoppingToken).ConfigureAwait(false);
        if (!probeOk) {
          MarkUnavailable("self-test probe round-trip failed");
          throw new InvalidOperationException(
            "Self-test probe failed: connection opened but pg_notify round-trip did not arrive within SelfTestTimeout.");
        }

        attempt = 0;
        MarkAvailable();
        var channelCount = _registry.AllChannels().Count;
        LogConnected(_logger, channelCount);
        _emitMode(SignalingModeName.LISTEN_NOTIFY, reason: $"connected; LISTENing on {channelCount} channel(s)");
        _keepaliveDueAt = _timeProvider.GetUtcNow() + _options.ListenKeepaliveInterval;

        // Slice 33.3 — real dispatch loop. WaitAsync blocks on the conn until either a
        // notification arrives (the lifetime's handler runs synchronously and
        // delivers to subscribers), its timeout fires (the resync recheck, or the keepalive
        // when it is due: issue SELECT 1), or a late Subscribe/Dispose triggers a resync
        // (issue LISTEN/UNLISTEN to match registry).
        // The shared _resyncSignal CTS is what _signalResync() cancels.
        while (KeepListening(conn.State, stoppingToken)) {
          await _listenOnceAsync(conn, lifetime, stoppingToken).ConfigureAwait(false);
        }
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        lock (_connectionGate) {
          _connection = null;
        }
        attempt++;
        MarkUnavailable(ex.Message);
        var delay = ComputeReconnectDelay(attempt, ex);
        LogReconnect(_logger, ex.Message, resolution.Source, _options.ConnectionStringKey ?? "(unset)", delay.TotalSeconds);
        try {
          await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          break;
        }
      } finally {
        lock (_connectionGate) {
          _connection = null;
        }
      }
    }

    MarkUnavailable("shutdown");
    LogStopped(_logger);
  }

  /// <summary>
  /// Whether the dispatch loop waits again: only while the host has not asked it to stop and the
  /// connection it listens on is still open.
  /// </summary>
  /// <param name="state">The listening connection's state.</param>
  /// <param name="stoppingToken">The host's stopping token.</param>
  /// <returns>True to wait for the next notification.</returns>
  /// <remarks>
  /// Its own method so its contract can be asserted, the way the exclusion procedure prefers to a
  /// skipped line. Usually a stop cancels the wait and a connection that drops fails it, so both
  /// leave by exception before this is asked again. It answers false when the wait ended normally
  /// (a notification was delivered) and the stop arrived during that delivery: the loop then leaves
  /// without an exception instead of waiting again.
  /// </remarks>
  internal static bool KeepListening(System.Data.ConnectionState state, CancellationToken stoppingToken) =>
    !stoppingToken.IsCancellationRequested && state == System.Data.ConnectionState.Open;

  /// <summary>
  /// One pass of the dispatch loop: resyncs the LISTEN set if asked, waits for a notification, a
  /// resync or the wait's timeout, and when the timeout finds the keepalive due checks the connection
  /// with <c>SELECT 1</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Npgsql's wait checks its token and then re-arms the read's own cancellation source, and
  /// re-arming discards a cancellation delivered in between (Npgsql 10.0.1, <c>NpgsqlConnector.Wait</c>
  /// and <c>ResettableCancellationTokenSource</c>). So a token cancel can go unseen while the wait sits
  /// on an idle socket, and nothing here relies on one alone:
  /// </para>
  /// <list type="bullet">
  /// <item>A stop ends the pass on the stopping token itself (see <see cref="AwaitWaitOrStopAsync"/>).</item>
  /// <item>Every wait carries a timeout (<see cref="ListenWaitTimeout"/>): the resync recheck,
  /// <see cref="ResyncRecheckInterval"/>, or what is left of
  /// <see cref="WhizbangNotificationOptions.ListenKeepaliveInterval"/> when that is shorter. Npgsql arms its timeout
  /// afresh on every read, after the reset that loses a cancel, so it cannot be lost; a wait that times out returns
  /// false and leaves the connection open (#2155), so a recheck costs no round trip.</item>
  /// <item>The keepalive runs on a timeout that finds it due by the clock: the keepalive interval has passed since the
  /// connection came up, its last keepalive, or the last message from the server. A recheck before then runs nothing
  /// (#2291).</item>
  /// <item>A resync still cancels the wait, which usually works and syncs at once. When the cancel is
  /// lost, the wait times out within one recheck, and the next pass drains the resync latch before it
  /// parks again, so the late subscription, and every one made behind it, is listened on by then,
  /// whatever the keepalive interval is (#2155, #2291).</item>
  /// </list>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Resync_WhoseWakeIsLost_IsListenedOnceTheWaitTimesOutAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Recheck_BeforeTheKeepaliveIsDue_DoesNotRunSelectOneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Keepalive_WhoseWakeIsLost_RunsSelectOneOnceTheWaitTimesOutAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Keepalive_DuringIdlePeriod_IssuesSelectOneAndStaysAvailableAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NpgsqlWaitTimeoutTests.cs:WaitAsync_TimeoutElapses_ReturnsFalseAndLeavesTheSameSessionOpenAsync</tests>
  private async Task _listenOnceAsync(
      NpgsqlConnection conn, ListenConnectionLifetime lifetime, CancellationToken stoppingToken) {
    using var resync = new CancellationTokenSource();
    Volatile.Write(ref _resyncSignal, resync);
    using var combined = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, resync.Token);

    // Drain the latch AFTER publishing the handle, so a request racing this point either
    // is seen here or finds the handle and cancels the wait below. Covers the request that
    // woke us, any that landed while we were syncing, and one whose cancel the wait lost.
    if (Interlocked.Exchange(ref _resyncPending, 0) == 1) {
      await SyncListensAsync(conn, stoppingToken).ConfigureAwait(false);
    }

    var ended = WaitEnd.Woken;
    try {
      var timeout = ListenWaitTimeout(_keepaliveDueAt - _timeProvider.GetUtcNow());
      var wait = WaitForMessageAsync(conn, timeout, combined.Token);
      lifetime.PendingWait = wait;
      // True: a notification arrived (or another backend message); the handler ran synchronously
      // inside the wait. False: the timeout passed with nothing to read.
      ended = await AwaitWaitOrStopAsync(wait, lifetime, stoppingToken).ConfigureAwait(false)
        ? WaitEnd.Message
        : WaitEnd.TimedOut;
    } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && combined.Token.IsCancellationRequested) {
      // A resync woke the wait: not a stop, and our own token. Asked in this order so the stop,
      // the case that matters, is the decision; a cancellation from none of our tokens still
      // escapes to the reconnect below. The next pass drains the latch and syncs.
    } finally {
      Volatile.Write(ref _resyncSignal, null);
    }
    if (ended == WaitEnd.Message) {
      // The server just spoke on this connection, which is what the keepalive would prove.
      _keepaliveDueAt = _timeProvider.GetUtcNow() + _options.ListenKeepaliveInterval;
    } else if (ended == WaitEnd.TimedOut && _timeProvider.GetUtcNow() >= _keepaliveDueAt) {
      // Verify the connection is still alive. If SELECT 1 throws, we'll fall into
      // the outer catch and reconnect. A timeout before this is only the resync recheck (#2291).
      await using var ping = WhizbangNpgsqlCommand.Unattributed(conn, "SELECT 1");
      _ = await ping.ExecuteScalarAsync(stoppingToken).ConfigureAwait(false);
      if (_aliveLockAwaitsSchema) {
        // #1636: the connection opened before the migration that creates the alive-lock function ran.
        await ClaimAliveLockAsync(conn, stoppingToken).ConfigureAwait(false);
      }
      _keepaliveDueAt = _timeProvider.GetUtcNow() + _options.ListenKeepaliveInterval;
    }
  }

  /// <summary>How one wait of the dispatch loop ended.</summary>
  private enum WaitEnd {
    /// <summary>A resync canceled it.</summary>
    Woken,
    /// <summary>A message from the server arrived.</summary>
    Message,
    /// <summary>Its timeout passed with nothing to read.</summary>
    TimedOut,
  }

  /// <summary>
  /// The longest the dispatch loop parks before it rechecks the resync latch: the bound on how long a
  /// subscription whose wake Npgsql lost waits to be listened on (#2291).
  /// </summary>
  /// <remarks>
  /// A constant rather than an option: a recheck that times out costs a timer and no round trip
  /// (NpgsqlWaitTimeoutTests), so there is nothing to trade it against, and the keepalive, which does cost a
  /// round trip, keeps its own <see cref="WhizbangNotificationOptions.ListenKeepaliveInterval"/>.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Resync_WhoseWakeIsLost_IsListenedOnceTheWaitTimesOutAsync</tests>
  internal static readonly TimeSpan ResyncRecheckInterval = TimeSpan.FromSeconds(1);

  /// <summary>
  /// The timeout of the dispatch loop's next wait: the resync recheck, or what is left of the keepalive
  /// interval when that is shorter, in whole milliseconds rounded up and never less than one (#2291).
  /// </summary>
  /// <param name="untilKeepalive">What is left of the keepalive interval; zero or less when it is due.</param>
  /// <returns>The timeout to hand the wait.</returns>
  /// <remarks>
  /// Npgsql reads a timeout of zero milliseconds as no timeout at all, so a keepalive already due waits one
  /// millisecond, and part of a millisecond rounds up, rather than parking the loop for good.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:ListenWaitTimeout_IsTheRecheckOrTheKeepaliveRemainder_NeverZeroAsync</tests>
  internal static TimeSpan ListenWaitTimeout(TimeSpan untilKeepalive) {
    var bound = untilKeepalive < ResyncRecheckInterval ? untilKeepalive : ResyncRecheckInterval;
    return TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(bound.TotalMilliseconds)));
  }

  /// <summary>
  /// Awaits the dispatch loop's wait, or the stop when the wait does not see it.
  /// </summary>
  /// <param name="wait">The wait the loop parked on.</param>
  /// <param name="lifetime">The connection's lifetime, which the stop closes.</param>
  /// <param name="stoppingToken">The host's stopping token.</param>
  /// <returns>The wait's own answer: true when a message arrived, false when its timeout passed.</returns>
  /// <remarks>
  /// On a stop with no delivery running, the lifetime is closed to deliveries and the stop leaves by
  /// exception at once, with the wait still reading if it missed the cancellation; the lifetime
  /// disposes the connection once that wait ends. A delivery running inside the wait refuses the
  /// close, and then the wait is awaited: it returns as soon as the callback does, so a stop never
  /// finishes in the middle of a delivery, and the loop leaves through its own guard.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Stop_WhileTheWaitMissesItsCancellation_StillCompletesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ListenConnectionLifetimeTests.cs:AwaitWaitOrStop_AStopDuringADelivery_WaitsForTheWaitAsync</tests>
  internal static async Task<bool> AwaitWaitOrStopAsync(
      Task<bool> wait, ListenConnectionLifetime lifetime, CancellationToken stoppingToken) {
    try {
      return await wait.WaitAsync(stoppingToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      if (lifetime.TryClose()) {
        throw;
      }
    }
    return await wait.ConfigureAwait(false);
  }

  /// <summary>
  /// The wait the dispatch loop parks on between notifications: Npgsql's own <c>WaitAsync</c>,
  /// bounded by a timeout. Returns true when a message arrived and false when the timeout passed.
  /// </summary>
  /// <remarks>
  /// Replaceable so a test can hand the loop a wait that never sees its cancellation, the way
  /// Npgsql's sometimes does not (see <see cref="_listenOnceAsync"/>). That miss is a race inside
  /// Npgsql a test cannot time; a wait that ignores its token makes the same state certain.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Stop_WhileTheWaitMissesItsCancellation_StillCompletesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyConnectionCoverageTests.cs:Resync_WhoseWakeIsLost_IsListenedOnceTheWaitTimesOutAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NpgsqlWaitTimeoutTests.cs:WaitAsync_NotificationAfterATimeout_ArrivesOnTheSameConnectionAsync</tests>
  internal Func<NpgsqlConnection, TimeSpan, CancellationToken, Task<bool>> WaitForMessageAsync { get; set; } =
    static (conn, timeout, cancellationToken) => conn.WaitAsync(timeout, cancellationToken);

  /// <summary>
  /// The self-test probe's wait for its own notification: Npgsql's <c>WaitAsync</c>, bounded by what is left of
  /// <see cref="WhizbangNotificationOptions.SelfTestTimeout"/>. Returns true when a message arrived and false when the
  /// timeout passed.
  /// </summary>
  /// <remarks>
  /// Separate from <see cref="WaitForMessageAsync"/> so a test can script the dispatch loop's waits without also
  /// holding the probe that has to succeed before the loop starts; replaceable so a test can hand the probe a wait
  /// that never sees its cancellation, the race this timeout exists for (#2138).
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgSharedNotifyProbeWaitTests.cs</tests>
  internal Func<NpgsqlConnection, TimeSpan, CancellationToken, Task<bool>> ProbeWaitAsync { get; set; } =
    static (conn, timeout, cancellationToken) => conn.WaitAsync(timeout, cancellationToken);

  /// <summary>
  /// Raised each time this connection claims the instance's alive-lock: when it opens, or on a later keepalive when it
  /// opened before the function that claims it existed. Must not block.
  /// </summary>
  /// <docs>fundamentals/workers/instance-liveness</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AliveLockSourcePostgresTests.cs:OnADatabaseWithoutTheFunctionYet_TheClaimWaitsQuietly_AndAKeepaliveMakesItOnceItExistsAsync</tests>
  public event Action? OnAliveLockClaimed;

  /// <summary>
  /// Claims the alive-lock on <paramref name="conn"/>, or, when the function that claims it does not exist yet (a fresh
  /// database, before migration 055 ran), records that the claim waits and makes it on a later keepalive (#1636).
  /// </summary>
  /// <remarks>
  /// Asking the catalog first keeps a starting instance from sending the server a call it cannot resolve: the claim
  /// used to fail with 42883 and a Warning on every fresh database, and was never made again until the connection was
  /// replaced. Any other failure is reported and treated as no lock, as before; the heartbeat remains the signal.
  /// </remarks>
  internal async Task ClaimAliveLockAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    try {
      await using (var probe = WhizbangNpgsqlCommand.Unattributed(conn)) {
        probe.CommandText = "SELECT to_regprocedure('claim_instance_alive_lock(uuid)') IS NOT NULL";
        _aliveLockAwaitsSchema = !ScalarResult.IsTrue(await probe.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
      }
      if (_aliveLockAwaitsSchema) {
        _aliveLockHeld = false;
        LogAliveLockAwaitsSchema(_logger);
        return;
      }
      await using var lockCmd = WhizbangNpgsqlCommand.Unattributed(conn);
      lockCmd.CommandText = "SELECT claim_instance_alive_lock(@instanceId)";
      lockCmd.Parameters.AddWithValue("@instanceId", _instanceProvider.InstanceId);
      var lockResult = await lockCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      _aliveLockHeld = ScalarResult.IsTrue(lockResult);
      if (_aliveLockHeld) {
        OnAliveLockClaimed?.Invoke();
      } else {
        // Uncommon: a duplicate-startup race left a previous session holding the lock.
        // Non-fatal: the heartbeat table fallback still functions.
        LogAliveLockNotAcquired(_logger);
      }
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // Treat as no lock; the heartbeat path remains the liveness signal.
      _aliveLockHeld = false;
      LogAliveLockClaimFailed(_logger, ex);
    }
  }

  /// <summary>
  /// Routes one notification to the subscribers registered for its channel. Called from each
  /// connection lifetime's Npgsql handler (<see cref="ListenConnectionLifetime.OnNotification"/>),
  /// and directly by tests of the routing, metrics and subscriber-failure handling.
  /// </summary>
  /// <remarks>
  /// Per-subscriber exceptions are caught and logged so one bad subscriber can't poison the dispatch
  /// loop. Self-test probe channels match no registered subscriber and no-op; the probe's own
  /// handler picks them up.
  /// </remarks>
  internal void DispatchNotification(string channel, string payload) {
    var subscribers = _registry.Get(channel);
    if (subscribers.IsEmpty) {
      return;
    }
    // Record the signal once, tagged by payload category. The known categories
    // ("outbox"/"inbox"/"perspective") map to the work-signal taxonomy emitted by
    // notify_instance_owners; anything else lands in "unknown" so a payload drift
    // (new SQL signal that the .NET side hasn't taught yet) is observable instead
    // of silent.
    var category = payload switch {
      "outbox" => "outbox",
      "inbox" => "inbox",
      "perspective" => "perspective",
      _ => "unknown",
    };
    _metrics?.SignalsReceived.Add(1, new KeyValuePair<string, object?>("category", category));
    foreach (var subscriber in subscribers) {
      try {
        subscriber.OnNotification(payload);
      } catch (Exception ex) {
        LogSubscriberCallbackFailed(_logger, channel, ex);
      }
    }
  }

  /// <summary>Records that the LISTEN/NOTIFY connection works: a probe round-trip succeeded.</summary>
  internal void MarkAvailable() => _transition(available: true, reason: "self-test probe succeeded (restored)");

  /// <summary>Records that the LISTEN/NOTIFY connection does not work, and why.</summary>
  /// <param name="failureReason">What failed, for the mode-transition log and <c>LastFailureReason</c>.</param>
  internal void MarkUnavailable(string failureReason) => _transition(available: false, reason: failureReason);

  private void _transition(bool available, string reason) {
    bool fire;
    lock (_availabilityGate) {
      // ProbeNowAsync can run concurrently with the BackgroundService loop's probe; both
      // record a transition. Guard it so OnAvailabilityChanged fires exactly
      // once per actual change.
      fire = _isAvailable != available;
      _isAvailable = available;
      var now = _timeProvider.GetUtcNow();
      if (available) {
        _lastVerifiedAt = now;
      } else {
        _lastFailureAt = now;
        _lastFailureReason = reason;
      }
    }
    if (fire) {
      // ConnectionState UpDownCounter tracks the LISTEN/NOTIFY connection status — sum across
      // pods gives "how many pods have a live notify connection right now," which is the gauge
      // ops want to alert on. Also emit a mode-transition log + counter so the audit trail
      // captures the runtime fallback / restore.
      _metrics?.ConnectionState.Add(available ? 1 : -1);
      var transitionMode = available ? SignalingModeName.LISTEN_NOTIFY : SignalingModeName.POLLING_ONLY;
      _emitMode(transitionMode, reason: reason);
      OnAvailabilityChanged?.Invoke(available);
    }
  }

  private void _emitMode(string mode, string reason) {
    LogSignalingMode(_logger, mode, reason);
    _metrics?.SignalingMode.Add(1,
      new KeyValuePair<string, object?>("mode", mode),
      new KeyValuePair<string, object?>("reason", reason));
  }

  /// <summary>Canonical short names for the signaling mode log + metric tag.</summary>
  internal static class SignalingModeName {
    public const string LISTEN_NOTIFY = "listen_notify";
    public const string POLLING_ONLY = "polling_only";
  }

  /// <summary>
  /// The random draw each reconnect wait is taken with, in [0, 1); null draws at random. A test fixes it.
  /// </summary>
  internal Func<double>? ReconnectJitter { get; set; }

  /// <summary>
  /// The wait before reconnect <paramref name="attempt"/> (#2915): a full-jitter draw under the exponential backoff, at
  /// least the refusal floor when the server refused the connection, so a fleet whose LISTEN connections dropped
  /// together does not reconnect together.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Notifications/ConnectionRetryJitterTests.cs</tests>
  internal TimeSpan ComputeReconnectDelay(int attempt, Exception failure) {
    var floor = Whizbang.Core.Workers.DatabaseAvailabilityOptions.RefusalFloorFor(
      failure, Whizbang.Core.Workers.DatabaseAvailabilityOptions.DefaultRefusalFloor);
    var draw = (ReconnectJitter ?? Whizbang.Core.Workers.FullJitterBackoff.RandomDraw)();
    return Whizbang.Core.Workers.FullJitterBackoff.Draw(_computeBackoff(attempt), floor, draw);
  }

  private TimeSpan _computeBackoff(int attempt) {
    var ms = _options.ListenReconnectInitialDelay.TotalMilliseconds
      * Math.Pow(_options.ListenReconnectBackoffMultiplier, attempt - 1);
    var capped = Math.Min(ms, _options.ListenReconnectMaxDelay.TotalMilliseconds);
    // Slice 33.2 — after FailuresBeforeFallback consecutive failures, stretch the retry
    // cadence to PeriodicReprobeInterval. The shorter ListenReconnectMaxDelay is right for
    // transient network blips; the longer PeriodicReprobeInterval is right for "the system
    // is fundamentally not working right now, check less often."
    if (attempt >= _options.FailuresBeforeFallback) {
      capped = Math.Max(capped, _options.PeriodicReprobeInterval.TotalMilliseconds);
    }
    return TimeSpan.FromMilliseconds(capped);
  }

  // Test hook — internal accessor for the registry so tests can introspect subscription state
  // without going through the public surface.
  internal NotifySubscriptionRegistry RegistryForTesting => _registry;

  /// <summary>
  /// Test hook: publishes the resync handle the dispatch loop would have published. The loop
  /// clears the handle before the source it points at is disposed, so the stale-handle path in
  /// <c>_signalResync</c> is only entered when an exception between publishing and clearing (a
  /// LISTEN sync that threw) leaves a disposed source visible while the connection backs off.
  /// That window cannot be held open from outside, and a Subscribe landing in it must still
  /// register rather than throw.
  /// </summary>
  internal void PublishResyncSignalForTesting(CancellationTokenSource? signal) =>
    Volatile.Write(ref _resyncSignal, signal);
  internal bool IsConnectionOpenForTesting {
    get {
      lock (_connectionGate) {
        return _connection is not null && _connection.State == System.Data.ConnectionState.Open;
      }
    }
  }

  /// <summary>
  /// The channels this connection currently holds a <c>LISTEN</c> on. Test hook, because the set
  /// is otherwise unobservable: PostgreSQL exposes no catalog for another session's listened
  /// channels, and "the NOTIFY stopped arriving" is an absence, which cannot be waited for. Without
  /// a way to see the set shrink, a shared connection that never UNLISTENs looks identical to one
  /// that does — while it accumulates channels for the life of the process.
  /// </summary>
  internal IReadOnlyCollection<string> ListenedChannelsForTesting {
    get {
      lock (_connectionGate) {
        return [.. _listenedChannels];
      }
    }
  }

  private sealed class SubscriptionHandle(PgSharedNotifyConnection owner, INotifySubscription subscription) : IDisposable {
    private int _disposed;
    public void Dispose() {
      if (Interlocked.Exchange(ref _disposed, 1) != 0) {
        return;
      }
      var wasLast = owner._registry.Remove(subscription);
      if (wasLast) {
        // Slice 33.3 — signal the dispatch loop to issue UNLISTEN. Same conn-thread-safety
        // reason as Subscribe: we can't run UNLISTEN here while the loop holds the conn.
        owner._signalResync();
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "PgSharedNotifyConnection disabled by SignalingMode=Polling or DisableNotifications=true")]
  static partial void LogDisabledByMode(ILogger logger);
  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "PgSharedNotifyConnection connected; LISTENing on {ChannelCount} registered channel(s)")]
  static partial void LogConnected(ILogger logger, int channelCount);
  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection disconnected ({Reason}); reconnecting in {DelaySeconds}s. Resolved connection from {ResolutionSource} for key '{ConnectionStringKey}'. " +
              "If Source=PooledKeyFallback, the connection is routed through pgbouncer and LISTEN/NOTIFY round-trips will fail — configure ConnectionStrings:{ConnectionStringKey}-direct " +
              "with a direct (non-pgbouncer) Postgres connection string.")]
  static partial void LogReconnect(ILogger logger, string reason, NotificationConnectionStringResolver.ResolutionSource resolutionSource, string connectionStringKey, double delaySeconds);
  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "PgSharedNotifyConnection stopped")]
  static partial void LogStopped(ILogger logger);
  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection disabled — no connection string resolved; running polling-only (set WhizbangNotificationOptions.ConnectionStringKey to enable)")]
  static partial void LogDisabledNoConnection(ILogger logger);
  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "PgSharedNotifyConnection resolved connection string from {Source} for key '{ConnectionStringKey}'")]
  static partial void LogResolvedConnection(ILogger logger, NotificationConnectionStringResolver.ResolutionSource source, string connectionStringKey);

  [LoggerMessage(EventId = 100, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection did not acquire the alive-lock — likely duplicate-startup race or migration 055 not yet applied. Heartbeat-table fallback remains the liveness signal.")]
  static partial void LogAliveLockNotAcquired(ILogger logger);

  [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection failed to claim the alive-lock; falling back to heartbeat-table liveness")]
  static partial void LogAliveLockClaimFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 102, Level = LogLevel.Debug,
    Message = "The alive-lock function does not exist yet; PgSharedNotifyConnection claims the lock on a keepalive once the migration that creates it has run")]
  static partial void LogAliveLockAwaitsSchema(ILogger logger);

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection resolved the POOLED connection (key '{ConnectionStringKey}') — LISTEN/NOTIFY will not work " +
              "through pgbouncer in transaction-pooling mode. Add ConnectionStrings:{ConnectionStringKey}-direct pointing to a direct " +
              "(non-pgbouncer) Postgres connection. Until then, the self-test probe will keep failing and notifications fall back to polling.")]
  static partial void LogPooledFallbackWarning(ILogger logger, string connectionStringKey);
  [LoggerMessage(EventId = 7, Level = LogLevel.Debug,
    Message = "PgSharedNotifyConnection LISTEN issued for {ChannelName}")]
  static partial void LogChannelListened(ILogger logger, string channelName);
  [LoggerMessage(EventId = 8, Level = LogLevel.Debug,
    Message = "PgSharedNotifyConnection UNLISTEN issued for {ChannelName}")]
  static partial void LogChannelUnlistened(ILogger logger, string channelName);
  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection LISTEN failed for {ChannelName}; subscription will be issued on next reconnect")]
  static partial void LogListenFailed(ILogger logger, string channelName, Exception ex);
  [LoggerMessage(EventId = 10, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection UNLISTEN failed for {ChannelName}; will be left as a no-op on conn close")]
  static partial void LogUnlistenFailed(ILogger logger, string channelName, Exception ex);
  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "PgSharedNotifyConnection subscriber callback threw on channel {Channel}; other subscribers continue")]
  static partial void LogSubscriberCallbackFailed(ILogger logger, string channel, Exception ex);

  [LoggerMessage(EventId = 12, Level = LogLevel.Information,
    Message = "PgSharedNotifyConnection connection diagnostics — Source={Source}, key='{ConnectionStringKey}', has user-id marker={HasUsername}, has secret marker={HasSecret}. If HasSecret=false and Azure rejects with SCRAM-SHA-256, the resolved string is missing a credential — check ConnectionStrings:{ConnectionStringKey}(-direct) config or upgrade Whizbang for the RelationalOptionsExtension fallback fix.")]
  static partial void LogConnectionDiagnostics(
    ILogger logger,
    NotificationConnectionStringResolver.ResolutionSource source,
    string connectionStringKey,
    bool hasUsername,
    bool hasSecret);

  // EventId 14 — single canonical "what mode are we in" log entry. Operators can grep for
  // "Whizbang signaling mode:" to see the latest mode + reason without having to correlate
  // four separate decision-point messages. Fires once at startup AND on every runtime
  // transition (NOTIFY drop → polling fallback, then probe-restored → NOTIFY active).
  [LoggerMessage(EventId = 14, Level = LogLevel.Information,
    Message = "Whizbang signaling mode: {Mode} ({Reason})")]
  static partial void LogSignalingMode(ILogger logger, string mode, string reason);
}
