// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Notifications;
using Whizbang.Core.Notifications.AppSignals;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Postgres <see cref="ISignalTransport"/> (push): publishes control-plane signals as
/// <c>pg_notify(channel, wireName)</c> and receives them by <c>LISTEN</c>ing through the shared
/// notify connection, then routing the wire-name back to typed dispatch via
/// <see cref="SignalTypeRegistry"/>. Payload is <em>doorbell-not-data</em> — only the signal's
/// wire-name crosses the wire; the subscriber fetches authoritative state from the database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Targeting.</strong> Broadcast signals go to <c>wh_signal_broadcast</c> — every instance
/// LISTENs and receives. Targeted signals go to <c>wh_work_i_&lt;instanceId&gt;</c> — one channel per
/// instance, listened to by that instance only, so only the owner wakes.
/// <see cref="SignalTarget.Streams"/> resolves owners via <c>notify_instance_owners_with_payload(kind, payload, uuid[])</c>
/// (same helper the SQL store procs use, so the routing rule is unified: pinned owner from
/// <c>wh_active_streams</c>, or deterministic partition-modulo target for unclaimed streams). The
/// wire name is both the debounce key and the payload; the doorbell form the store procs call takes
/// only a kind from the closed doorbell vocabulary.
/// <see cref="SignalTarget.Instance"/> emits <c>pg_notify</c> directly to that one instance's channel.
/// </para>
/// <para>
/// <strong>Coordination channels (#2046).</strong> The coordination signals travel on channels of their own, by the
/// names and payloads an older release uses (<see cref="PgSignalWire"/>): this transport LISTENs on each and delivers
/// the typed signal, and publishes them through the bus's one SQL function, <c>wh_publish_signal</c>, which records a
/// durable signal (with its payload) in the same statement as its NOTIFY.
/// </para>
/// <para>
/// <strong>Application topics (#2046).</strong> The bus's <see cref="IAppSignalChannel"/> hands each topic here: a topic
/// travels on <c>wh_app_&lt;topic&gt;</c>, LISTENed while it has a subscriber, with the payload fanned out in memory to
/// every handler. This is the only place in the library that issues NOTIFY or LISTEN outside the shared connection
/// itself, and the coordination source guard holds it there.
/// </para>
/// <para>
/// <strong>Transactional publish (#2076).</strong> A topic published inside the caller's transaction is sent inside it,
/// on the caller's connection, and delivered only on commit; inside a <c>TransactionScope</c> it is sent once the scope
/// commits; anything else is sent at once on a connection of its own. See <see cref="PublishTopicAsync"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public sealed partial class PostgresSignalTransport(
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  ISharedNotifyConnection sharedConnection,
  IServiceInstanceProvider instanceProvider,
  ILogger<PostgresSignalTransport> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  INotificationDataSource? notificationDataSource = null,
  SignalBusLivenessState? busLiveness = null,
  TimeProvider? timeProvider = null
) : ISignalTransport, ISignalTopicTransport, IDisposable {
  /// <summary>Broadcast channel every instance listens on.</summary>
  internal const string BROADCAST_CHANNEL = "wh_signal_broadcast";

  private readonly WhizbangNotificationOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
  private readonly ISharedNotifyConnection _sharedConnection = sharedConnection ?? throw new ArgumentNullException(nameof(sharedConnection));
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider ?? throw new ArgumentNullException(nameof(instanceProvider));
  private readonly ILogger<PostgresSignalTransport> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private readonly INotificationConnectionStringFallback? _connectionStringFallback = connectionStringFallback;
  private readonly INotificationDataSource? _notificationDataSource = notificationDataSource;
  private readonly SignalBusLivenessState? _busLiveness = busLiveness;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

  private ISignalSink? _sink;
  private IDisposable? _broadcastSubscription;
  private IDisposable? _instanceSubscription;
  private IDisposable[] _boundSubscriptions = [];
  private readonly ConcurrentDictionary<string, TopicSubscription> _byTopic = new(StringComparer.Ordinal);
  private Dictionary<Type, string>? _typeToWireName;
  private Dictionary<string, SignalTypeEntry>? _wireNameToEntry;

  /// <summary>The per-instance channel this transport LISTENs on for targeted signals.</summary>
  internal string InstanceChannel => $"wh_work_i_{_instanceProvider.InstanceId:D}";

  /// <inheritdoc />
  public Task StartAsync(ISignalSink sink, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(sink);
    _sink = sink;

    // Build routing maps from the combined cross-assembly registry (populated by module initializers).
    var all = SignalTypeRegistry.GetAll();
    var typeMap = new Dictionary<Type, string>();
    var wireMap = new Dictionary<string, SignalTypeEntry>(StringComparer.Ordinal);
    foreach (var entry in all) {
      typeMap[entry.SignalType] = entry.WireName;
      wireMap[entry.WireName] = entry;
    }
    _typeToWireName = typeMap;
    _wireNameToEntry = wireMap;

    // LISTEN on broadcast (all instances) AND this instance's per-owner channel (targeted).
    _broadcastSubscription = _sharedConnection.Subscribe(new BroadcastSubscription(this));
    _instanceSubscription = _sharedConnection.Subscribe(new InstanceSubscription(this));
    // #2046: and on each coordination channel, by the name an older release uses.
    _boundSubscriptions = [.. PgSignalWire.Bindings.Select(binding => _sharedConnection.Subscribe(new BoundSubscription(this, binding)))];
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public async ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target, CancellationToken cancellationToken = default)
    where TSignal : ISignal {
    if (_typeToWireName is null) {
      // Routing maps are built in StartAsync — this publish beat the hosted start (or the bus was
      // never started at all). Say THAT, not "not in the registry": the misleading version of
      // this message hid a fleet-wide dead doorbell route for weeks (issue #505).
      LogPublishBeforeStart(_logger, TypeNameFormatter.DisplayName(typeof(TSignal)));
      return;
    }
    if (!_typeToWireName.TryGetValue(typeof(TSignal), out var wireName)) {
      // Genuinely not in the registry — cannot route on the wire (the type must be a discoverable ISignal).
      LogUnregisteredSignal(_logger, TypeNameFormatter.DisplayName(typeof(TSignal)));
      return;
    }

    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback, ConnectionRole.Signal).WithAppliedSearchPath();
    // Prefer the registered notification data source - the only path that
    // works under UseNpgsql(NpgsqlDataSource), where the resolver's fallback
    // string has had its credentials stripped by Npgsql.
    var plan = NotificationConnectionPlan.Create(_notificationDataSource, resolution);
    if (!plan.IsAvailable) {
      LogPublishSkippedNoConnection(_logger, wireName);
      return;
    }

    await using var conn = await plan.OpenAsync(cancellationToken);

    // #2046: a coordination signal travels on its own channel, through the bus's SQL publish, which records a durable
    // one (payload and all) in the same statement as the NOTIFY.
    if (PgSignalWire.ForType(typeof(TSignal)) is { } binding) {
      var payload = signal is IPayloadSignal carried ? carried.Payload : string.Empty;
      var durableWireName = TSignal.DeliveryClass == SignalDeliveryClass.Durable ? wireName : null;
      await _publishBoundAsync(conn, binding.Channel, payload, durableWireName, cancellationToken);
      return;
    }

    // Durable signals persist to wh_signals BEFORE the NOTIFY so a tail on any instance
    // can replay them if the NOTIFY was dropped. Best-effort signals go NOTIFY-only.
    if (TSignal.DeliveryClass == SignalDeliveryClass.Durable) {
      await _appendDurableAsync(conn, wireName, target, cancellationToken);
    }

    switch (target.Kind) {
      case SignalTargetKind.Broadcast:
        await _publishBroadcastAsync(conn, wireName, cancellationToken);
        break;
      case SignalTargetKind.Instance:
        await _publishInstanceAsync(conn, wireName, target.InstanceId, cancellationToken);
        break;
      case SignalTargetKind.Streams:
        await _publishStreamsAsync(conn, wireName, target.StreamIds, cancellationToken);
        break;
    }
  }

  private static async Task _appendDurableAsync(NpgsqlConnection conn, string wireName, SignalTarget target, CancellationToken ct) {
    // Instance-targeted signals persist the specific target; broadcast + streams-targeted
    // signals persist with target_instance_id NULL and every instance's tail delivers.
    // (Streams-targeted durable signals are unusual — the wire-side notify_instance_owners
    // routing IS the delivery for the fast path; the durable log's role for streams is
    // "if any tail is behind, deliver again." Broadcasting is the safe fallback.)
    Guid? persistedTarget = target.Kind == SignalTargetKind.Instance ? target.InstanceId : null;
    await using var cmd = new WhizbangNpgsqlCommand(
      "INSERT INTO wh_signals (wire_name, target_instance_id) VALUES (@wire_name, @target_instance_id)", conn);
    cmd.Parameters.AddWithValue("wire_name", wireName);
    cmd.Parameters.Add(new NpgsqlParameter("target_instance_id", NpgsqlTypes.NpgsqlDbType.Uuid) {
      Value = (object?)persistedTarget ?? DBNull.Value,
    });
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task _publishBoundAsync(
      NpgsqlConnection conn, string channel, string payload, string? durableWireName, CancellationToken ct) {
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_publish_signal(@channel, @payload, @wire_name)", conn);
    cmd.Parameters.AddWithValue(nameof(channel), channel);
    cmd.Parameters.AddWithValue(nameof(payload), payload);
    cmd.Parameters.Add(new NpgsqlParameter("wire_name", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)durableWireName ?? DBNull.Value });
    _ = await cmd.ExecuteScalarAsync(ct);
  }

  private static async Task _publishBroadcastAsync(NpgsqlConnection conn, string wireName, CancellationToken ct) {
    await using var cmd = new WhizbangNpgsqlCommand("SELECT pg_notify(@channel, @payload)", conn);
    cmd.Parameters.AddWithValue("channel", BROADCAST_CHANNEL);
    cmd.Parameters.AddWithValue("payload", wireName);
    _ = await cmd.ExecuteScalarAsync(ct);
  }

  private static async Task _publishInstanceAsync(NpgsqlConnection conn, string wireName, Guid instanceId, CancellationToken ct) {
    await using var cmd = new WhizbangNpgsqlCommand("SELECT pg_notify(@channel, @payload)", conn);
    cmd.Parameters.AddWithValue("channel", $"wh_work_i_{instanceId:D}");
    cmd.Parameters.AddWithValue("payload", wireName);
    _ = await cmd.ExecuteScalarAsync(ct);
  }

  private static async Task _publishStreamsAsync(NpgsqlConnection conn, string wireName, IReadOnlyList<Guid> streamIds, CancellationToken ct) {
    // Reuse the same notify_instance_owners helper the SQL store procs already call — one NOTIFY
    // per unique owner across the input streams, with deterministic partition-modulo fallback for
    // streams not yet pinned in wh_active_streams. See migration 045_NotifyInstanceOwners.sql.
    // The general form, notify_instance_owners_with_payload: the debounce key and the NOTIFY payload are
    // separate arguments (migration 141, issue #702). A signal's key is its wire name, which is
    // also what the wire carries; the two-argument form is the doorbell form and accepts only the
    // doorbell vocabulary.
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT notify_instance_owners_with_payload(@kind, @payload, @stream_ids)", conn);
    cmd.Parameters.AddWithValue("kind", wireName);
    cmd.Parameters.AddWithValue("payload", wireName);
    var streamArray = new Guid[streamIds.Count];
    for (var i = 0; i < streamIds.Count; i++) {
      streamArray[i] = streamIds[i];
    }
    cmd.Parameters.Add(new NpgsqlParameter("stream_ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) {
      Value = streamArray,
    });
    _ = await cmd.ExecuteScalarAsync(ct);
    // #720: stream-targeted signals go through the debounced helper, which now queues instead of
    // notifying inside the caller's transaction; ring on this autocommit connection right away so a
    // signal is delivered as promptly as before.
    await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, logger: null, ct);
  }

  private void _onNotification(string payload) {
    // Any payload arriving here proves the wire route is alive end-to-end — stamp it for the
    // doorbell-liveness monitor before any routing decision (even unknown wire-names count).
    _busLiveness?.MarkWireSignalReceived(_time.GetUtcNow());
    var sink = _sink;
    var map = _wireNameToEntry;
    // Nothing to route to, or nothing this host routes: an unknown wire-name (a signal type not
    // present here) is ignored, and so is a payload arriving before StartAsync published the sink
    // and the routing map — which the subscriptions being created inside StartAsync, after both are
    // set, means cannot actually happen, so it shares this exit rather than owning an unreachable one.
    if (sink is null || map is null || !map.TryGetValue(payload, out var entry)) {
      return;
    }
    // Enqueue-and-return: dispatch runs on the shared connection's receive loop, so handlers must
    // be non-blocking. Complete synchronously where possible; otherwise observe off the loop.
    try {
      var pending = entry.Dispatch(sink, CancellationToken.None);
      if (!pending.IsCompletedSuccessfully) {
        _ = _observeAsync(pending, payload);
      }
    } catch (Exception ex) {
      LogDispatchThrew(_logger, payload, ex);
    }
  }

  private void _onBoundNotification(PgSignalWire.Binding binding, string payload) {
    _busLiveness?.MarkWireSignalReceived(_time.GetUtcNow());
    // The coordination subscriptions are made in StartAsync after the sink and the routing map are set, and released
    // by Dispose, so a notification here always finds both.
    var wireName = _typeToWireName!.GetValueOrDefault(binding.SignalType, binding.Channel);
    try {
      var pending = binding.Dispatch(_sink!, payload, CancellationToken.None);
      if (!pending.IsCompletedSuccessfully) {
        _ = _observeAsync(pending, wireName);
      }
    } catch (Exception ex) {
      LogDispatchThrew(_logger, wireName, ex);
    }
  }

  private async Task _observeAsync(ValueTask pending, string wireName) {
    try {
      await pending.ConfigureAwait(false);
    } catch (Exception ex) {
      LogDispatchThrew(_logger, wireName, ex);
    }
  }

  /// <summary>Per-transport broadcast LISTEN registration on the shared connection.</summary>
  private sealed class BroadcastSubscription(PostgresSignalTransport owner) : INotifySubscription {
    public string ChannelName => BROADCAST_CHANNEL;
    public void OnNotification(string payload) => owner._onNotification(payload);
  }

  /// <summary>Per-transport per-instance-owned LISTEN registration on the shared connection.</summary>
  private sealed class InstanceSubscription(PostgresSignalTransport owner) : INotifySubscription {
    public string ChannelName => owner.InstanceChannel;
    public void OnNotification(string payload) => owner._onNotification(payload);
  }

  /// <summary>One coordination channel's LISTEN registration (#2046).</summary>
  private sealed class BoundSubscription(PostgresSignalTransport owner, PgSignalWire.Binding binding) : INotifySubscription {
    public string ChannelName => binding.Channel;
    public void OnNotification(string payload) => owner._onBoundNotification(binding, payload);
  }

  // ============================================================
  // Application topics (#2046): the bus's IAppSignalChannel hands each topic here.
  // ============================================================

  /// <summary>
  /// Test seam: called once a publish deferred to a <see cref="System.Transactions.TransactionScope"/>'s outcome is
  /// settled, with the channel and whether the notification was sent (false on rollback, with no connection, or when the
  /// send failed). Lets a test prove a rolled-back scope sent nothing without waiting on time.
  /// </summary>
  internal Action<string, bool> DeferredTopicSettled { get; set; } = static (_, _) => { };

  /// <inheritdoc />
  /// <remarks>
  /// <para>Where the notification is sent (#2076):</para>
  /// <list type="number">
  ///   <item><description>
  ///     Inside the caller's open Npgsql <paramref name="transaction"/>, on its connection: PostgreSQL delivers it when the
  ///     transaction commits and discards it on rollback (or when the savepoint it was sent in rolls back).
  ///   </description></item>
  ///   <item><description>
  ///     Inside a <see cref="System.Transactions.TransactionScope"/>: on a connection of its own once the scope commits,
  ///     nothing on rollback. It is not sent on an enlisted connection: a second connection enlisted in one scope makes the
  ///     commit two-phase, which PostgreSQL refuses unless prepared transactions are enabled, and would fail the caller's
  ///     commit. A send that fails after the commit is logged, since nobody awaits it.
  ///   </description></item>
  ///   <item><description>
  ///     Otherwise at once, on a connection of its own, as before. Another provider's transaction is treated as none; an
  ///     Npgsql transaction that already finished is refused by Npgsql, so the publish fails instead of escaping it.
  ///   </description></item>
  /// </list>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AppSignalTransactionalPublishTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperAppSignalTransactionTests.cs</tests>
  public async Task PublishTopicAsync(string topic, string payload, DbTransaction? transaction, CancellationToken cancellationToken = default) {
    var channel = AppSignalTopicValidator.ToChannelName(topic);
    payload ??= string.Empty;
    if (transaction is NpgsqlTransaction npgsqlTransaction) {
      // An open transaction always has its connection; a finished one makes Npgsql refuse the command, which surfaces
      // rather than silently sending outside the transaction the caller asked for.
      await _notifyAsync(npgsqlTransaction.Connection!, npgsqlTransaction, channel, payload, cancellationToken);
      return;
    }
    if (System.Transactions.Transaction.Current is { } ambient) {
      ambient.TransactionCompleted += (_, _) => _onAmbientCompleted(ambient, channel, payload);
      return;
    }
    _ = await _publishNowAsync(channel, payload, cancellationToken);
  }

  private void _onAmbientCompleted(System.Transactions.Transaction ambient, string channel, string payload) {
    if (ambient.TransactionInformation.Status != System.Transactions.TransactionStatus.Committed) {
      DeferredTopicSettled(channel, false);
      return;
    }
    // Off the completing thread, with the caller's context left behind: a connection opened in the finished scope's flow
    // would try to enlist in it.
    using (ExecutionContext.SuppressFlow()) {
      _ = Task.Run(() => _publishAfterCommitAsync(channel, payload));
    }
  }

  private async Task _publishAfterCommitAsync(string channel, string payload) {
    var delivered = false;
    try {
      delivered = await _publishNowAsync(channel, payload, CancellationToken.None);
    } catch (Exception ex) {
      LogTopicPublishAfterCommitFailed(_logger, channel, ex);
    }
    DeferredTopicSettled(channel, delivered);
  }

  private async Task<bool> _publishNowAsync(string channel, string payload, CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback, ConnectionRole.Signal).WithAppliedSearchPath();
    var plan = NotificationConnectionPlan.Create(_notificationDataSource, resolution);
    if (!plan.IsAvailable) {
      LogTopicPublishSkippedNoConnection(_logger, channel);
      return false;
    }

    await using var conn = await plan.OpenAsync(cancellationToken);
    await _notifyAsync(conn, transaction: null, channel, payload, cancellationToken);
    return true;
  }

  private static async Task _notifyAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string channel, string payload, CancellationToken cancellationToken) {
    await using var cmd = new WhizbangNpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection, transaction);
    cmd.Parameters.AddWithValue(nameof(channel), channel);
    cmd.Parameters.AddWithValue(nameof(payload), payload);
    _ = await cmd.ExecuteScalarAsync(cancellationToken);
  }

  /// <inheritdoc />
  public IDisposable SubscribeTopic(string topic, Func<string, CancellationToken, Task> handler) {
    ArgumentNullException.ThrowIfNull(handler);
    _ = AppSignalTopicValidator.Validate(topic);
    // One LISTEN per topic, however many handlers: the first handler creates it, and the payload fans out in memory.
    var topicSub = _byTopic.GetOrAdd(topic, t => new TopicSubscription(this, t));
    topicSub.AddHandler(handler);
    return new TopicHandle(this, topic, handler);
  }

  private void _removeTopicHandler(string topic, Func<string, CancellationToken, Task> handler) {
    // One condition rather than an early return: the "topic already gone" arm happens only when a concurrent removal
    // dropped the entry between this handle being taken out and disposed. The last handler drops the LISTEN; the next
    // subscribe to the topic creates a fresh one.
    if (_byTopic.TryGetValue(topic, out var topicSub) &&
        !topicSub.RemoveHandler(handler) &&
        _byTopic.TryRemove(topic, out var removed)) {
      removed.Dispose();
    }
  }

  /// <summary>One topic's LISTEN on the shared connection, fanning each payload out to the topic's handlers.</summary>
  private sealed class TopicSubscription : INotifySubscription, IDisposable {
    private readonly PostgresSignalTransport _owner;
    private readonly string _topic;
    private readonly List<Func<string, CancellationToken, Task>> _handlers = [];
    private readonly Lock _gate = new();
    private IDisposable? _sharedSubscriptionHandle;

    public TopicSubscription(PostgresSignalTransport owner, string topic) {
      _owner = owner;
      _topic = topic;
      ChannelName = AppSignalTopicValidator.ToChannelName(topic);
      _sharedSubscriptionHandle = owner._sharedConnection.Subscribe(this);
    }

    public string ChannelName { get; }

    public void OnNotification(string payload) {
      Func<string, CancellationToken, Task>[] snapshot;
      lock (_gate) {
        snapshot = [.. _handlers];
      }
      foreach (var h in snapshot) {
        try {
          _ = h(payload, CancellationToken.None);
        } catch (Exception ex) {
          LogTopicHandlerThrew(_owner._logger, _topic, ex);
        }
      }
    }

    public void AddHandler(Func<string, CancellationToken, Task> handler) {
      lock (_gate) {
        _handlers.Add(handler);
      }
    }

    public bool RemoveHandler(Func<string, CancellationToken, Task> handler) {
      lock (_gate) {
        _handlers.Remove(handler);
        return _handlers.Count > 0;
      }
    }

    public void Dispose() {
      _sharedSubscriptionHandle?.Dispose();
      _sharedSubscriptionHandle = null;
    }
  }

  private sealed class TopicHandle(PostgresSignalTransport parent, string topic, Func<string, CancellationToken, Task> handler) : IDisposable {
    private int _disposed;

    public void Dispose() {
      if (Interlocked.Exchange(ref _disposed, 1) == 0) {
        parent._removeTopicHandler(topic, handler);
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "PostgresSignalTransport.PublishAsync skipped: no connection string resolved (wireName={WireName})")]
  static partial void LogPublishSkippedNoConnection(ILogger logger, string wireName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "PostgresSignalTransport.PublishAsync: signal type {SignalType} is not in the SignalTypeRegistry; not routed to the wire")]
  static partial void LogUnregisteredSignal(ILogger logger, string signalType);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "PostgresSignalTransport: dispatch for wire-name {WireName} threw; other signals continue")]
  static partial void LogDispatchThrew(ILogger logger, string wireName, Exception ex);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "PostgresSignalTransport.PublishAsync: transport not started — StartAsync has not run, so signal {SignalType} cannot be routed to the wire. " +
              "The signal bus is hosted by SignalBusHostedService (AddWhizbangSignalBus); if this repeats after startup, the bus was never started")]
  static partial void LogPublishBeforeStart(ILogger logger, string signalType);

  [LoggerMessage(EventId = 5, Level = LogLevel.Debug,
    Message = "PostgresSignalTransport.PublishTopicAsync skipped: no connection string resolved (channel={Channel})")]
  static partial void LogTopicPublishSkippedNoConnection(ILogger logger, string channel);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "PostgresSignalTransport: a handler for application topic {Topic} threw; other handlers continue")]
  static partial void LogTopicHandlerThrew(ILogger logger, string topic, Exception ex);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "PostgresSignalTransport: the application signal on {Channel}, held for its TransactionScope to commit, could not be sent after the commit; subscribers will not hear it")]
  static partial void LogTopicPublishAfterCommitFailed(ILogger logger, string channel, Exception ex);

  /// <summary>Releases the broadcast, per-instance and coordination-channel LISTEN registrations on the shared connection.</summary>
  public void Dispose() {
    _broadcastSubscription?.Dispose();
    _instanceSubscription?.Dispose();
    foreach (var bound in _boundSubscriptions) {
      bound.Dispose();
    }
    _boundSubscriptions = [];
  }
}
