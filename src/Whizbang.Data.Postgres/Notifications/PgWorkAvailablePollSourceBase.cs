// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Postgres-backed <see cref="BasePollSignalSource{TSignal}"/> for the work-available doorbell
/// signals. Concrete subclasses supply a detection query against the corresponding work table
/// (<c>wh_outbox</c>, <c>wh_inbox</c>, <c>wh_perspective_events</c>) and this base handles the
/// connection resolution, parameter binding, and safety-net logging.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Doorbell semantics.</strong> The subclass's SQL is an <c>EXISTS</c>-style detection
/// probe scoped to this pod's <see cref="IServiceInstanceProvider.InstanceId"/> — cheap, indexed,
/// and idempotent. It returns <c>true</c> when the target table has any unclaimed row assigned to
/// this instance; the subscriber (e.g. <c>ClaimWorker</c>) then runs the authoritative claim path.
/// A duplicate signal is harmless — the subscriber always fetches state from the DB.
/// </para>
/// <para>
/// <strong>NOTIFY-down backstop.</strong> When the push transport is healthy the poll runs at a
/// relaxed interval (correctness backstop); if NOTIFY is unavailable the pull source carries the
/// full wake load without any code change on the subscriber side.
/// </para>
/// <para>
/// <strong>Tight only while the database answers (#2909).</strong> NOTIFY going down most often means the database
/// went down, and tightening then turns every instance into a connection storm against a server that is restarting.
/// The source tightens only while the database answers and LISTEN does not: never while its own last tick failed, and
/// never while the instance's shared <see cref="IDatabaseAvailability"/> says the database is unavailable. A tick
/// that fails backs off with full jitter (at least the refusal floor for a refused connection, and what is left of
/// the shared window); while the shared window is open a tick sends nothing; the first tick that answers reports the
/// database available and, if NOTIFY is still down, tightens. The probe never touches the LISTEN connection or its pool.
/// </para>
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
public abstract partial class PgWorkAvailablePollSourceBase<TSignal> : BasePollSignalSource<TSignal>
  where TSignal : ISignal, new() {
  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly IServiceInstanceProvider _instanceProvider;
  private readonly ILogger _logger;
  private readonly INotificationConnectionStringFallback? _connectionStringFallback;
  private readonly IProbeDataSource? _notificationDataSource;
  private readonly INotifySignalingGate? _signalingGate;
  private readonly TimeSpan _relaxedInterval;
  private volatile bool _notifyDown;

  /// <summary>Tight cadence used while the NOTIFY push transport is unavailable.</summary>
  private static readonly TimeSpan _tightInterval = TimeSpan.FromMilliseconds(500);

  /// <summary>Constructor.</summary>
  protected PgWorkAvailablePollSourceBase(
    TimeProvider clock,
    TimeSpan interval,
    IOptions<WhizbangNotificationOptions> options,
    IConfiguration configuration,
    IServiceInstanceProvider instanceProvider,
    ILogger logger,
    INotificationConnectionStringFallback? connectionStringFallback = null,
    INotifySignalingGate? signalingGate = null,
    IProbeDataSource? notificationDataSource = null
  ) : base(clock, interval, WorkAvailablePollDefaults.IdleBackoff) {
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    ArgumentNullException.ThrowIfNull(configuration);
    _configuration = configuration;
    ArgumentNullException.ThrowIfNull(instanceProvider);
    _instanceProvider = instanceProvider;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _connectionStringFallback = connectionStringFallback;
    _notificationDataSource = notificationDataSource;
    _signalingGate = signalingGate;
    _relaxedInterval = interval;

    // Adaptive: when the NOTIFY push transport goes unavailable, tighten the poll cadence so
    // this source can carry the wake load until push recovers. When push comes back, relax to
    // the ctor interval (5s default) — NOTIFY carries latency and we don't need to be tight.
    if (_signalingGate is not null) {
      _signalingGate.OnAvailabilityChanged += _onGateAvailabilityChanged;
    }
  }

  private void _onGateAvailabilityChanged(bool nowAvailable) {
    _notifyDown = !nowAvailable;
    Reschedule(_notifyDown && _databaseAnswers ? _tightInterval : _relaxedInterval);
  }

  /// <summary>Whether the database answered this source's last tick and the instance has not found it unavailable.</summary>
  private bool _databaseAnswers => !IsBackingOff && DatabaseAvailability?.IsAvailable != false;

  /// <summary>
  /// The instance's shared database-unavailable state (#2915): a failed tick reports to it, a tick sends nothing while
  /// its backoff window is open, and the source tightens only while it says the database is available. Null keeps the
  /// source's own backoff only.
  /// </summary>
  /// <docs>fundamentals/workers/transient-database-failures#database-unavailable</docs>
  public IDatabaseAvailability? DatabaseAvailability { get; init; }

  /// <inheritdoc />
  protected override TimeSpan OnTickFailed(Exception exception) {
    var shared = DatabaseAvailability?.ReportFailure(exception) ?? TimeSpan.Zero;
    var refusal = DatabaseAvailabilityOptions.RefusalFloorFor(exception, DatabaseAvailabilityOptions.DefaultRefusalFloor);
    return shared > refusal ? shared : refusal;
  }

  /// <inheritdoc />
  protected override void OnTickRecovered() {
    if (_notifyDown && _databaseAnswers) {
      Reschedule(_tightInterval);
    }
  }

  /// <summary>The probe lane this probe opens connections from (#2910), or null for its own connection string.</summary>
  internal IProbeDataSource? ProbeDataSource => _notificationDataSource;

  /// <summary>
  /// The schema-ready gate. While it is closed a tick detects nothing and sends no query: the tables the detection
  /// reads may not exist yet, and nothing claims work before the gate opens anyway (#1636). Null detects on every
  /// tick.
  /// </summary>
  /// <docs>fundamentals/signal-bus/signal-bus</docs>
  public ISchemaReadyGate? SchemaReadyGate { get; init; }

  /// <summary>
  /// SQL that returns a single boolean — <c>true</c> if any unclaimed work exists for this
  /// instance, <c>false</c> otherwise. The subclass parameter <c>@instance_id</c> is bound to
  /// <see cref="IServiceInstanceProvider.InstanceId"/> by the base class.
  /// </summary>
  protected abstract string DetectSql { get; }

  /// <inheritdoc />
  protected sealed override async ValueTask<bool> DetectAsync(CancellationToken cancellationToken) {
    if (SchemaReadyGate is { IsReady: false }) {
      return false;   // #1636: the tables this reads may not exist yet, and nothing claims work before the gate opens
    }
    if (DatabaseAvailability is { WaitBeforeAttempt: var wait } && wait > TimeSpan.Zero) {
      return false;   // #2915: the instance found the database unavailable; wait out its window without connecting
    }
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback, Whizbang.Core.Configuration.ConnectionRole.Probe).WithAppliedSearchPath();
    // Prefer the registered notification data source - the only path that
    // works under UseNpgsql(NpgsqlDataSource), where the resolver's fallback
    // string has had its credentials stripped by Npgsql.
    var plan = NotificationConnectionPlan.ForProbe(_notificationDataSource, resolution);
    if (!plan.IsAvailable) {
      return false;   // no connection available — nothing to detect; NOTIFY path will drive us when the DB comes back
    }
    await using var conn = await plan.OpenAsync(cancellationToken);
    await using var cmd = new WhizbangNpgsqlCommand(DetectSql, conn);
    cmd.Parameters.AddWithValue("instance_id", _instanceProvider.InstanceId);
    var result = await cmd.ExecuteScalarAsync(cancellationToken);
    DatabaseAvailability?.ReportSuccess();
    return ScalarResult.IsTrue(result);
  }

  /// <inheritdoc />
  protected override void OnTickError(Exception ex) {
    // Log at Warning — a single failed poll is not fatal (the NOTIFY push path or the next tick
    // will retry), but sustained failures should be visible in observability.
    LogDetectFailed(_logger, TypeNameFormatter.DisplayName(typeof(TSignal)), ex);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Work-available poll source {SignalType} detection failed; will retry on next tick")]
  static partial void LogDetectFailed(ILogger logger, string signalType, Exception ex);
}
