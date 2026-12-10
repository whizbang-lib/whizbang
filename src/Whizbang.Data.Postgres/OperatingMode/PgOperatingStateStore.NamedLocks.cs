// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Locks;
using Whizbang.Core.Priority;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>The named-lock engine (#1390, migration 882) in this database: every call is one statement.</summary>
/// <docs>fundamentals/locks/named-locks</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
public sealed partial class PgOperatingStateStore : INamedLockStore, ILockStoreEpochSource {
  private const string GRANTED = "granted";
  private const string HOLDING = "holding";
  private const string DONE = "done";
  private const string OPERATION_ID = "operation_id";
  private const string LOCK_NAME = "lock_name";
  private const string WAIT_COLUMNS =
    "request_seq, granted_token, victim, what, token, lock_name, scope_key, lock_key, message_id, waiter_kind, message_type, cycle";

  /// <inheritdoc />
  public async Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(acquire);
    foreach (var request in acquire.Requests) {
      request.Validate();
    }
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT status, lock_name, scope_key, lock_key, token, operation_id, mode, reentered, lease_expires_at, reason, holder_kind "
      + "FROM wh_lock_acquire(@requests, @operation_id, @holder_kind, @instance_id, @priority, @message_id, @saga_name, @saga_id)", conn);
    cmd.Parameters.Add(_jsonb("requests", _requestsJson(acquire.Requests)));
    cmd.Parameters.Add(_uuid(OPERATION_ID, acquire.OperationId));
    cmd.Parameters.Add(_smallint("holder_kind", (short)acquire.HolderKind));
    cmd.Parameters.Add(_uuid("instance_id", acquire.InstanceId));
    cmd.Parameters.Add(_smallint("priority", (short)acquire.Priority));
    cmd.Parameters.Add(_uuid("message_id", acquire.MessageId));
    cmd.Parameters.Add(_text("saga_name", acquire.SagaName));
    cmd.Parameters.Add(_uuid("saga_id", acquire.SagaId));
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var grants = new List<LockGrant>();
    var blockers = new List<LockBlocker>();
    var vacancies = new List<LockVacancy>();
    var outcome = LockAcquireOutcome.Granted;
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var status = reader.GetString(0);
      var name = reader.GetString(1);
      var scope = reader.GetString(2);
      var key = reader.GetString(3);
      var token = reader.GetInt64(4);
      var op = _guidOrNull(reader, 5);
      var holderKind = (LockHolderKind)reader.GetInt16(10);
      switch (status) {
        case GRANTED:
          grants.Add(new LockGrant(token, name, scope, key, (LockMode)reader.GetInt16(6), op, reader.GetBoolean(7),
            reader.GetFieldValue<DateTimeOffset>(8)));
          break;
        case "vacated":
        case "renewed":
          vacancies.Add(new LockVacancy(token, name, scope, key, op, holderKind, reader.GetString(9)));
          break;
        default:
          blockers.Add(new LockBlocker(name, scope, key, token, op, (LockMode)reader.GetInt16(6), reader.GetFieldValue<DateTimeOffset>(8),
            Queued: reader.GetString(9) == "queued"));
          outcome = _worst(outcome, status switch {
            "upgrade" => LockAcquireOutcome.UpgradeRefused,
            "violation" => LockAcquireOutcome.OrderViolation,
            _ => LockAcquireOutcome.Contended,
          });
          break;
      }
    }
    return outcome == LockAcquireOutcome.Granted
      ? new LockAcquireResult(outcome, grants, [], vacancies)
      : new LockAcquireResult(outcome, [], blockers, vacancies);
  }

  private static LockAcquireOutcome _worst(LockAcquireOutcome held, LockAcquireOutcome next) => next > held ? next : held;

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(tokens);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT token, lock_name, scope_key, lock_key, operation_id, holder_kind FROM wh_lock_release_tokens(@tokens, @reason, @actor)", conn);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(tokens), NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = tokens.ToArray() });
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    cmd.Parameters.AddWithValue(nameof(actor), actor);
    return await _readReleasedAsync(cmd, reason, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(
      Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT token, lock_name, scope_key, lock_key, operation_id, holder_kind FROM wh_lock_release_operation(@operation_id, @lock_name, @reason, @actor)",
      conn);
    cmd.Parameters.AddWithValue(OPERATION_ID, operationId);
    cmd.Parameters.Add(_text(LOCK_NAME, lockName));
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    cmd.Parameters.AddWithValue(nameof(actor), actor);
    return await _readReleasedAsync(cmd, reason, cancellationToken).ConfigureAwait(false);
  }

  private static async Task<IReadOnlyList<LockVacancy>> _readReleasedAsync(WhizbangNpgsqlCommand cmd, string reason, CancellationToken cancellationToken) {
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var released = new List<LockVacancy>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      released.Add(new LockVacancy(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), _guidOrNull(reader, 4),
        (LockHolderKind)reader.GetInt16(5), reason));
    }
    return released;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(tokens);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT token, lease_expires_at FROM wh_lock_renew(@tokens)", conn);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(tokens), NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = tokens.ToArray() });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var renewed = new Dictionary<long, DateTimeOffset>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      renewed[reader.GetInt64(0)] = reader.GetFieldValue<DateTimeOffset>(1);
    }
    return renewed;
  }

  /// <inheritdoc />
  public async Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_lock_renew_operation(@operation_id)", conn);
    cmd.Parameters.AddWithValue(OPERATION_ID, operationId);
    return (int)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_lock_is_held(@token)", conn);
    cmd.Parameters.AddWithValue(nameof(token), token);
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(wait);
    wait.Request.Validate();
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT " + WAIT_COLUMNS + " FROM wh_lock_enqueue(@request, @operation_id, @holder_kind, @instance_id, @priority, @message_id, @wait_ms)", conn);
    _addWaitParameters(cmd, wait);
    return await _readEnqueuedAsync(cmd, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>Always: the inbox row moves onto the waiter and 871's re-dispatcher returns it on grant.</remarks>
  public bool CanPark => true;

  /// <inheritdoc />
  public async Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(wait);
    wait.Request.Validate();
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT " + WAIT_COLUMNS + " FROM wh_lock_park_request(@parked_id, @request, @operation_id, @holder_kind, @instance_id, @priority, @wait_ms)",
      conn);
    cmd.Parameters.AddWithValue("parked_id", messageId);
    _addWaitParameters(cmd, wait with { MessageId = messageId });
    return await _readEnqueuedAsync(cmd, cancellationToken).ConfigureAwait(false);
  }

  private static void _addWaitParameters(WhizbangNpgsqlCommand cmd, LockWaitCall wait) {
    cmd.Parameters.Add(_jsonb("request", _requestJson(wait.Request)));
    cmd.Parameters.Add(_uuid(OPERATION_ID, wait.OperationId));
    cmd.Parameters.Add(_smallint("holder_kind", (short)wait.HolderKind));
    cmd.Parameters.Add(_uuid("instance_id", wait.InstanceId));
    cmd.Parameters.Add(_smallint("priority", (short)wait.Priority));
    cmd.Parameters.Add(_uuid("message_id", wait.MessageId));
    cmd.Parameters.AddWithValue("wait_ms", (long)wait.Wait.TotalMilliseconds);
  }

  private static async Task<LockEnqueueResult> _readEnqueuedAsync(WhizbangNpgsqlCommand cmd, CancellationToken cancellationToken) {
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    long? requestSeq = null;
    long? granted = null;
    Guid? victim = null;
    IReadOnlyList<Guid> cycle = [];
    var released = new List<LockVacancy>();
    var refused = new List<LockRefusedWait>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var what = reader.GetString(3);
      if (what == DONE) {
        requestSeq = _longOrNull(reader, 0);
        granted = _longOrNull(reader, 1);
        continue;
      }
      victim = reader.GetGuid(2);
      cycle = reader.GetFieldValue<Guid[]>(11);
      _readVictimRow(reader, 3, victim.Value, released, refused);
    }
    return new LockEnqueueResult(requestSeq, granted, victim is { } v ? new LockDeadlock(cycle, v, released, refused) : null);
  }

  /// <summary>
  /// One row of what a deadlock's victim lost: what, token, lock, scope, key, message id, waiter kind and message type, in
  /// consecutive columns from <paramref name="what"/> on (the enqueue and the scan place them at different offsets).
  /// </summary>
  private static void _readVictimRow(NpgsqlDataReader reader, int what, Guid victim, List<LockVacancy> released, List<LockRefusedWait> refused) {
    var token = reader.GetInt64(what + 1);
    var name = reader.GetString(what + 2);
    var scope = reader.GetString(what + 3);
    var key = reader.GetString(what + 4);
    if (reader.GetString(what) == HOLDING) {
      released.Add(new LockVacancy(token, name, scope, key, victim, LockHolderKind.Operation, LockReasons.DEADLOCK_VICTIM));
      return;
    }
    var parked = reader.GetInt16(what + 6) == 1;
    refused.Add(new LockRefusedWait(token, name, scope, key, victim, _guidOrNull(reader, what + 5),
      reader.IsDBNull(what + 7) ? null : reader.GetString(what + 7), parked, LockReasons.DEADLOCK));
  }

  /// <inheritdoc />
  public async Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT state, token, lease_expires_at FROM wh_lock_pickup(@request_seq)", conn);
    cmd.Parameters.AddWithValue("request_seq", requestSeq);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var state = reader.GetString(0) switch {
      GRANTED => LockPickupState.Granted,
      "pending" => LockPickupState.Pending,
      _ => LockPickupState.Gone,
    };
    return new LockPickup(state, _longOrNull(reader, 1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2));
  }

  /// <inheritdoc />
  public async Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_lock_abandon_wait(@request_seq, @reason)", conn);
    cmd.Parameters.AddWithValue("request_seq", requestSeq);
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT request_seq, lock_name, scope_key, lock_key, message_id, waiter_kind, message_type FROM wh_lock_cancel_waits(@operation_id)", conn);
    cmd.Parameters.AddWithValue(OPERATION_ID, operationId);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var canceled = new List<LockRefusedWait>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      canceled.Add(new LockRefusedWait(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), operationId,
        _guidOrNull(reader, 4), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt16(5) == 1, LockReasons.CANCELED));
    }
    return canceled;
  }

  /// <inheritdoc />
  public async Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT kind, token, lock_name, scope_key, lock_key, operation_id, holder_kind, reason, message_id, message_type FROM wh_lock_reap(@batch, @pickup)",
      conn);
    cmd.Parameters.AddWithValue(nameof(batch), batch);
    cmd.Parameters.AddWithValue(nameof(pickup), pickup);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var holdings = new List<LockVacancy>();
    var waits = new List<LockRefusedWait>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var token = reader.GetInt64(1);
      var name = reader.GetString(2);
      var scope = reader.GetString(3);
      var key = reader.GetString(4);
      var op = _guidOrNull(reader, 5);
      if (reader.GetString(0) == HOLDING) {
        holdings.Add(new LockVacancy(token, name, scope, key, op, (LockHolderKind)reader.GetInt16(6), reader.GetString(7)));
        continue;
      }
      var messageId = _guidOrNull(reader, 8);
      waits.Add(new LockRefusedWait(token, name, scope, key, op, messageId, reader.IsDBNull(9) ? null : reader.GetString(9),
        messageId is not null, reader.GetString(7)));
    }
    return new LockReapResult(holdings, waits);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT cycle, victim, what, token, lock_name, scope_key, lock_key, message_id, waiter_kind, message_type FROM wh_lock_find_cycles(@limit)", conn);
    cmd.Parameters.AddWithValue(nameof(limit), limit);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var found = new List<(Guid[] Cycle, Guid Victim, List<LockVacancy> Released, List<LockRefusedWait> Refused)>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var cycle = reader.GetFieldValue<Guid[]>(0);
      var victim = reader.GetGuid(1);
      if (found.Count == 0 || found[^1].Victim != victim || !found[^1].Cycle.SequenceEqual(cycle)) {
        found.Add((cycle, victim, [], []));
      }
      _readVictimRow(reader, 2, victim, found[^1].Released, found[^1].Refused);
    }
    return [.. found.Select(f => new LockDeadlock(f.Cycle, f.Victim, f.Released, f.Refused))];
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(filter);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT token, lock_name, scope_key, lock_key, mode, holder_kind, operation_id, holder_instance_id, priority, permits, lock_order, "
      + "acquired_at, lease_expires_at, acquired_by_message_id, failover_suspect "
      + "FROM wh_lock_holdings_list(@lock_name, @scope_key, @lock_key, @operation_id)", conn);
    _addFilter(cmd, filter);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var holdings = new List<LockHoldingInfo>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      holdings.Add(new LockHoldingInfo(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), (LockMode)reader.GetInt16(4),
        (LockHolderKind)reader.GetInt16(5), _guidOrNull(reader, 6), _guidOrNull(reader, 7), (WorkBucket)reader.GetInt16(8),
        reader.GetInt32(9), reader.GetInt32(10), reader.GetFieldValue<DateTimeOffset>(11), reader.GetFieldValue<DateTimeOffset>(12),
        _guidOrNull(reader, 13), reader.GetBoolean(14)));
    }
    return holdings;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(filter);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT request_seq, lock_name, scope_key, lock_key, mode, operation_id, waiter_kind, priority, permits, requested_at, deadline, "
      + "granted_token, parked_message_id FROM wh_lock_waiters_list(@lock_name, @scope_key, @lock_key, @operation_id)", conn);
    _addFilter(cmd, filter);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var waiters = new List<LockWaiterInfo>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      waiters.Add(new LockWaiterInfo(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), (LockMode)reader.GetInt16(4), _guidOrNull(reader, 5),
        reader.GetInt16(6) == 1, (WorkBucket)reader.GetInt16(7), reader.GetInt32(8), reader.GetFieldValue<DateTimeOffset>(9),
        reader.GetFieldValue<DateTimeOffset>(10), _longOrNull(reader, 11), _guidOrNull(reader, 12)));
    }
    return waiters;
  }

  private static void _addFilter(WhizbangNpgsqlCommand cmd, LockFilter filter) {
    cmd.Parameters.Add(_text(LOCK_NAME, filter.LockName));
    cmd.Parameters.Add(_text("scope_key", filter.ScopeKey));
    cmd.Parameters.Add(_text("lock_key", filter.Key));
    cmd.Parameters.Add(_uuid(OPERATION_ID, filter.OperationId));
  }

  /// <inheritdoc />
  public async Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_lock_purge(@retention, @batch)", conn);
    cmd.Parameters.AddWithValue("retention", historyRetention);
    cmd.Parameters.AddWithValue(nameof(batch), batch);
    return (int)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <inheritdoc />
  public async Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT failed_over, suspect_token, operation_id, lock_name, scope_key, lock_key FROM wh_lock_failover_check(@epoch, @window, @gap)", conn);
    cmd.Parameters.AddWithValue(nameof(epoch), epoch);
    cmd.Parameters.AddWithValue("window", suspectWindow);
    cmd.Parameters.AddWithValue("gap", tokenGap);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var failedOver = false;
    var suspects = new List<LockVacancy>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      failedOver |= reader.GetBoolean(0);
      if (!reader.IsDBNull(1)) {
        suspects.Add(new LockVacancy(reader.GetInt64(1), reader.GetString(3), reader.GetString(4), reader.GetString(5), _guidOrNull(reader, 2),
          LockHolderKind.Operation, "failover_suspect"));
      }
    }
    return new LockFailoverResult(failedOver, suspects);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(definitions);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT lock_name, stored_kind, stored_permits, keys, holdings FROM wh_lock_definition_drift(@definitions)", conn);
    cmd.Parameters.Add(_jsonb(nameof(definitions), _json(writer => {
      writer.WriteStartArray();
      foreach (var definition in definitions) {
        writer.WriteStartObject();
        writer.WriteString("n", definition.Name);
        writer.WriteNumber("kind", (int)definition.Kind);
        writer.WriteNumber("permits", definition.Permits);
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
    })));
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var drift = new List<LockDefinitionDrift>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      drift.Add(new LockDefinitionDrift(reader.GetString(0), (LockKind)reader.GetInt16(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4)));
    }
    return drift;
  }

  /// <inheritdoc />
  /// <remarks>
  /// The timeline id of the last checkpoint, which a promotion advances; where the role may not read it, the server's start
  /// time, which a failover also changes.
  /// </remarks>
  public async Task<string> CurrentEpochAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    try {
      await using var timeline = new WhizbangNpgsqlCommand("SELECT 'timeline:' || timeline_id FROM pg_control_checkpoint()", conn);
      return (string)(await timeline.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege) {
      await using var started = new WhizbangNpgsqlCommand("SELECT 'started:' || pg_postmaster_start_time()::TEXT", conn);
      return (string)(await started.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
  }

  private static string _requestsJson(IReadOnlyList<LockRequest> requests) => _json(writer => {
    writer.WriteStartArray();
    foreach (var request in requests) {
      _writeRequest(writer, request);
    }
    writer.WriteEndArray();
  });

  private static string _requestJson(LockRequest request) => _json(writer => _writeRequest(writer, request));

  private static void _writeRequest(Utf8JsonWriter writer, LockRequest request) {
    writer.WriteStartObject();
    writer.WriteString("n", request.Definition.Name);
    writer.WriteString("s", request.ScopeKey);
    writer.WriteString("k", request.Key);
    writer.WriteNumber("kind", (int)request.Definition.Kind);
    writer.WriteNumber("permits", request.Definition.Permits);
    writer.WriteNumber("mode", (int)request.EffectiveMode);
    writer.WriteNumber("w", request.Weight);
    writer.WriteNumber("order", request.Definition.Order);
    writer.WriteNumber("lease_ms", (long)request.Lease.TotalMilliseconds);
    writer.WriteEndObject();
  }

  private static string _json(Action<Utf8JsonWriter> write) {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream)) {
      write(writer);
    }
    return Encoding.UTF8.GetString(stream.ToArray());
  }

  private static NpgsqlParameter _jsonb(string name, string json) => new(name, NpgsqlDbType.Jsonb) { Value = json };

  private static NpgsqlParameter _uuid(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = (object?)value ?? DBNull.Value };

  private static NpgsqlParameter _smallint(string name, short value) => new(name, NpgsqlDbType.Smallint) { Value = value };

  private static Guid? _guidOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

  private static long? _longOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
}
