// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Tails <c>wh_signals</c> on a periodic interval, delivering any <see cref="SignalDeliveryClass.Durable"/>
/// signal appended since the last tick to the bus. Each pod maintains its own cursor in
/// <c>wh_signal_cursors</c>; new pods initialize their cursor to <c>MAX(wh_signals.id)</c> so they do not
/// replay pre-startup history. Broadcast-scoped durable rows deliver to every pod's tail; instance-scoped
/// durable rows deliver only to their targeted pod.
/// </summary>
/// <remarks>
/// <para>
/// The tail is <em>at-least-once + idempotent</em>: signals are doorbells; the subscriber fetches
/// authoritative state from the database. A duplicate delivery costs one extra state fetch. Cursor
/// advancement uses "advance to the max id we just consumed" — if the loop crashes after dispatch but
/// before cursor UPDATE, the next tick redelivers those rows.
/// </para>
/// <para>
/// A coordination decision (#2046: a role released, an assignment published) carries its payload in the log, and the
/// tail rebuilds the typed signal from it through the bus's wire binding (<see cref="PgSignalWire"/>), so a subscriber
/// that missed the notification is told what changed, not only that something did.
/// </para>
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Notifications/PgNotificationStackStartupGateTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinationSignalsSqlTests.cs:TheTail_ReplaysAMissedDecision_WithItsPayloadAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public sealed partial class PgDurableSignalTailWorker(
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  ISignalSink sink,
  ILogger<PgDurableSignalTailWorker> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  ICoordinationDataSource? notificationDataSource = null,
  ProbeCadenceMetrics? probeMetrics = null,
  TimeProvider? timeProvider = null
) : BackgroundService {
  private readonly WhizbangNotificationOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider ?? throw new ArgumentNullException(nameof(instanceProvider));
  private readonly ISignalSink _sink = sink ?? throw new ArgumentNullException(nameof(sink));
  private readonly ILogger<PgDurableSignalTailWorker> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private readonly INotificationConnectionStringFallback? _connectionStringFallback = connectionStringFallback;
  private readonly ICoordinationDataSource? _notificationDataSource = notificationDataSource;
  private readonly ProbeCadenceMetrics? _probeMetrics = probeMetrics;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  /// <summary>Opens the worker's connections; a test replaces it to decide how an open ends.</summary>
  internal Func<NotificationConnectionPlan, CancellationToken, ValueTask<Npgsql.NpgsqlConnection>> Opener { get; init; } =
    static (plan, cancellationToken) => plan.OpenAsync(cancellationToken);

  // Initializers run in declaration order, so the _options initializer above has already refused a null.
  private readonly Whizbang.Core.Workers.AdaptiveIdleBackoff _cadence = CreateBackoff(options.Value);

  /// <summary>
  /// The fastest tail cadence, used while signals are flowing. Kept modest: the fast path is
  /// NOTIFY; this only plugs missed notifies.
  /// </summary>
  internal static readonly TimeSpan TickFloor = TimeSpan.FromSeconds(2);

  /// <summary>
  /// Builds the tail cadence: <see cref="TickFloor"/> while ticks deliver signals, doubling on
  /// each empty tick up to the polling fallback interval, and snapping back to the floor on the
  /// first tick that delivers. An idle fleet therefore costs one scan per instance per fallback
  /// interval instead of one every two seconds, and a busy one keeps the original cadence. The
  /// ceiling is an option that already exists, so no new knob is introduced.
  /// </summary>
  /// <param name="options">The notification options; the ceiling is its polling fallback interval.</param>
  /// <returns>The backoff for one worker.</returns>
  public static Whizbang.Core.Workers.AdaptiveIdleBackoff CreateBackoff(WhizbangNotificationOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var ceiling = options.PollingFallbackInterval < TickFloor ? TickFloor : options.PollingFallbackInterval;
    return new Whizbang.Core.Workers.AdaptiveIdleBackoff(TickFloor, ceiling);
  }


  private Dictionary<string, SignalTypeEntry>? _wireNameToEntry;

  /// <summary>Replaces the wire map; for tests that drive a tick against a chosen set of signal types.</summary>
  internal void UseWireMap(Dictionary<string, SignalTypeEntry> map) => _wireNameToEntry = map;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // The very first act below is INSERTing this pod's cursor into wh_signal_cursors —
    // a table the migration creates. The host starts this worker at Accept commands (#1636).

    _wireNameToEntry = _buildWireMap();

    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback).WithAppliedSearchPath();
    // Prefer the registered notification data source - the only path that
    // works under UseNpgsql(NpgsqlDataSource), where the resolver's fallback
    // string has had its credentials stripped by Npgsql.
    var plan = NotificationConnectionPlan.ForCoordination(_notificationDataSource, resolution);
    if (!plan.IsAvailable) {
      LogNoConnectionString(_logger);
      return;
    }

    // Initialize the cursor to the current MAX(id) on first startup so we don't replay pre-startup
    // history. If a cursor row already exists (this pod's second boot), leave it alone.
    try {
      await _initializeCursorAsync(plan, stoppingToken);
    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
      return;
    } catch (Exception ex) {
      LogInitializeCursorFailed(_logger, ex);
    }

    while (!stoppingToken.IsCancellationRequested) {
      var delivered = 0;
      try {
        delivered = await TickOnceAsync(plan, stoppingToken);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        LogTickFailed(_logger, ex);
      }

      // A failed tick counts as idle: backing off is the right response to a struggling database too.
      var found = delivered > 0;
      _probeMetrics?.RecordTick(ProbeCadenceMetrics.PROBE_DURABLE_SIGNAL_TAIL, found);
      var delay = _cadence.Next(found);
      try {
        await Task.Delay(delay, _time, stoppingToken);
      } catch (OperationCanceledException) {
        break;
      }
    }
  }

  private async Task _initializeCursorAsync(NotificationConnectionPlan plan, CancellationToken ct) {
    await using var conn = await Opener(plan, ct);
    await using var cmd = new WhizbangNpgsqlCommand(@"
      INSERT INTO wh_signal_cursors (instance_id, last_delivered_signal_id, updated_at)
      VALUES (@instance_id, COALESCE((SELECT MAX(id) FROM wh_signals), 0), NOW())
      ON CONFLICT (instance_id) DO NOTHING;", conn);
    cmd.Parameters.AddWithValue("instance_id", _instanceProvider.InstanceId);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// One tail pass: reads the signals past this instance's cursor, delivers them to local
  /// subscribers, and advances the cursor. The count it returns drives the idle backoff.
  /// </summary>
  /// <returns>The number of signals delivered to local subscribers by this tick.</returns>
  internal async Task<int> TickOnceAsync(NotificationConnectionPlan plan, CancellationToken ct) {
    var map = _wireNameToEntry;
    if (map is null || map.Count == 0) {
      return 0;   // no signal types discovered, nothing to dispatch
    }

    await using var conn = await Opener(plan, ct);

    // Fetch rows > cursor scoped to this instance (broadcast OR my instance-target).
    // ORDER BY id caps memory and preserves emission order; batch size prevents runaway
    // reads if the tail falls far behind.
    await using var readCmd = new WhizbangNpgsqlCommand(@"
      SELECT s.id, s.wire_name, COALESCE(s.payload, '')
      FROM wh_signals s
      JOIN wh_signal_cursors c ON c.instance_id = @instance_id
      WHERE s.id > c.last_delivered_signal_id
        AND (s.target_instance_id IS NULL OR s.target_instance_id = @instance_id)
      ORDER BY s.id
      LIMIT 500;", conn);
    readCmd.Parameters.AddWithValue("instance_id", _instanceProvider.InstanceId);

    long maxSeenId = 0;
    var dispatched = new List<(SignalTypeEntry Entry, string Payload)>();
    await using (var reader = await readCmd.ExecuteReaderAsync(ct)) {
      while (await reader.ReadAsync(ct)) {
        var id = reader.GetInt64(0);
        var wireName = reader.GetString(1);
        if (id > maxSeenId) { maxSeenId = id; }
        if (map.TryGetValue(wireName, out var entry)) {
          dispatched.Add((entry, reader.GetString(2)));
        }
        // Unknown wire-names on the durable path are still "consumed" (cursor advances past
        // them) — they belong to types this pod doesn't know about, and no local subscriber
        // could handle them anyway. Retain the max-seen so we don't loop.
      }
    }

    foreach (var (entry, payload) in dispatched) {
      try {
        // A coordination signal is rebuilt from its payload; any other durable signal is a doorbell.
        var pending = PgSignalWire.ForType(entry.SignalType) is { } binding
          ? binding.Dispatch(_sink, payload, ct)
          : entry.Dispatch(_sink, ct);
        if (!pending.IsCompletedSuccessfully) {
          await pending.ConfigureAwait(false);
        }
      } catch (Exception ex) {
        LogDispatchThrew(_logger, entry.WireName, ex);
      }
    }

    if (maxSeenId > 0) {
      await using var upd = new WhizbangNpgsqlCommand(@"
        UPDATE wh_signal_cursors
           SET last_delivered_signal_id = GREATEST(last_delivered_signal_id, @max_id),
               updated_at = NOW()
         WHERE instance_id = @instance_id;", conn);
      upd.Parameters.AddWithValue("instance_id", _instanceProvider.InstanceId);
      upd.Parameters.AddWithValue("max_id", maxSeenId);
      await upd.ExecuteNonQueryAsync(ct);
    }

    return dispatched.Count;
  }

  private static Dictionary<string, SignalTypeEntry> _buildWireMap() {
    var wireMap = new Dictionary<string, SignalTypeEntry>(StringComparer.Ordinal);
    foreach (var entry in SignalTypeRegistry.GetAll()) {
      wireMap[entry.WireName] = entry;
    }
    return wireMap;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "PgDurableSignalTailWorker: no connection string resolved; durable tail disabled")]
  static partial void LogNoConnectionString(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "PgDurableSignalTailWorker: cursor initialization failed")]
  static partial void LogInitializeCursorFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "PgDurableSignalTailWorker: tick failed; will retry on next interval")]
  static partial void LogTickFailed(ILogger logger, Exception ex);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "PgDurableSignalTailWorker: dispatch for wire-name {WireName} threw; other signals continue")]
  static partial void LogDispatchThrew(ILogger logger, string wireName, Exception ex);
}
