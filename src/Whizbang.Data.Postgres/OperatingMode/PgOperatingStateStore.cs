// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Notifications;
using Whizbang.Core.OperatingMode;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>
/// The Postgres side of the operating state (#2712): the persisted runtime row and its history
/// (<see cref="IOperatingStateStore"/>), and the environment fence's database half
/// (<see cref="IEnvironmentBindingStore"/>). Every write is one function of migration 860, in its own transaction, so
/// a runtime request, its history row and its announcement on the signal bus commit together.
/// </summary>
/// <remarks>
/// It opens its connection the way the coordination does (the registered notification data source first), because a
/// connection string read back from a data source has had its password stripped. The database's place is read from the
/// opened connection: the host and database it actually reached.
/// </remarks>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs</tests>
public sealed partial class PgOperatingStateStore : IOperatingStateStore, IEnvironmentBindingStore {
  private const string REQUEST_ID_PARAMETER = "request_id";
  private const string BINDING_COLUMNS = "binding_id, db_host, db_name, broker_namespace, environment_id, bound_at, bound_by";

  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<ICoordinationDataSource?> _notificationDataSource;

  /// <summary>Creates the store over the given connection sources.</summary>
  /// <param name="options">The notification options (connection string, search path).</param>
  /// <param name="configuration">The host's configuration.</param>
  /// <param name="connectionStringFallback">A driver's connection string, when there is no notification one.</param>
  /// <param name="notificationDataSource">The registered notification data source, preferred when present.</param>
  public PgOperatingStateStore(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      ICoordinationDataSource? notificationDataSource = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource) {
  }

  /// <summary>
  /// Creates the store with its connection sources resolved when it first opens a connection: resolving a data source
  /// can build a DbContext model, which registering the operating state must not do.
  /// </summary>
  internal PgOperatingStateStore(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      Func<INotificationConnectionStringFallback?> connectionStringFallback,
      Func<ICoordinationDataSource?> notificationDataSource) {
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    _connectionStringFallback = connectionStringFallback;
    _notificationDataSource = notificationDataSource;
  }

  /// <inheritdoc />
  public async Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT mode, reason, actor, sequence, changed_at, binding_id, request_id, source, fleet_sequence, fleet_request_id, expires_at "
      + "FROM wh_operating_state WHERE id = 1", conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new PersistedOperatingState(
      reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
      reader.GetFieldValue<DateTimeOffset>(4),
      await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(5),
      reader.GetGuid(6)) {
      // #2713: who wrote it, the fencing token, and the expiry.
      Source = string.Equals(reader.GetString(7), nameof(OperatingStateSource.Fleet), StringComparison.Ordinal)
        ? OperatingStateSource.Fleet : OperatingStateSource.Runtime,
      FleetSequence = reader.GetInt64(8),
      FleetRequestId = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(9),
      ExpiresAt = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(10),
    };
  }

  /// <inheritdoc />
  public async Task<PersistedOperatingState?> WriteFleetAsync(
      Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, string mode, Guid? bindingId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT sequence, changed_at FROM wh_request_fleet_operating_mode(@mode, @request_id, @reason, @actor, @binding_id, @fleet_sequence, @expires_at)",
      conn);
    cmd.Parameters.AddWithValue(nameof(mode), mode);
    cmd.Parameters.AddWithValue(REQUEST_ID_PARAMETER, request.RequestId);
    cmd.Parameters.AddWithValue("reason", request.Reason);
    cmd.Parameters.AddWithValue("actor", request.Actor);
    cmd.Parameters.Add(new NpgsqlParameter("binding_id", NpgsqlDbType.Uuid) { Value = (object?)bindingId ?? DBNull.Value });
    cmd.Parameters.AddWithValue("fleet_sequence", request.FleetSequence);
    cmd.Parameters.Add(new NpgsqlParameter("expires_at", NpgsqlDbType.TimestampTz) { Value = (object?)request.ExpiresAt ?? DBNull.Value });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new PersistedOperatingState(
      mode, request.Reason, request.Actor, reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1), bindingId, request.RequestId) {
      Source = OperatingStateSource.Fleet,
      FleetSequence = request.FleetSequence,
      FleetRequestId = request.RequestId,
      ExpiresAt = request.ExpiresAt,
    };
  }

  /// <inheritdoc />
  public async Task<PersistedOperatingState> WriteAsync(
      string mode, Guid requestId, string reason, string actor, Guid? bindingId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT sequence, changed_at FROM wh_request_operating_mode(@mode, @request_id, @reason, @actor, @binding_id)", conn);
    cmd.Parameters.AddWithValue(nameof(mode), mode);
    cmd.Parameters.AddWithValue(REQUEST_ID_PARAMETER, requestId);
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    cmd.Parameters.AddWithValue(nameof(actor), actor);
    cmd.Parameters.Add(new NpgsqlParameter("binding_id", NpgsqlDbType.Uuid) { Value = (object?)bindingId ?? DBNull.Value });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new PersistedOperatingState(mode, reason, actor, reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1), bindingId, requestId);
  }

  /// <inheritdoc />
  public async Task RecordAsync(
      OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_record_operating_state_history(@source, @from_mode, @to_mode, @reason, @actor)", conn);
    cmd.Parameters.AddWithValue(nameof(source), source.ToString());
    cmd.Parameters.AddWithValue("from_mode", fromMode);
    cmd.Parameters.AddWithValue("to_mode", toMode);
    cmd.Parameters.AddWithValue(nameof(reason), reason);
    cmd.Parameters.AddWithValue(nameof(actor), actor);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>
  /// The place is read on the direct connection the stamper lane resolves (#2910): <c>&lt;key&gt;-direct</c>, then
  /// <c>&lt;key&gt;</c>, in the order the coordination stores used before they moved to the pooled <c>&lt;key&gt;</c>.
  /// A pooler's host and database alias are not the database's place, and a binding recorded before the move would
  /// otherwise read as a restored copy and refuse the start.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/CoordinationThroughPoolerTests.cs:TheCoordinationStoresAndProbes_WorkThroughATransactionModePoolerAsync</tests>
  public async Task<(string Host, string Database)> CurrentDatabaseAsync(CancellationToken cancellationToken) {
    await using var conn = DirectPlace?.Invoke()?.DataSource is { } direct
      ? await direct.OpenConnectionAsync(cancellationToken).ConfigureAwait(false)
      : await _openAsync(cancellationToken).ConfigureAwait(false);
    return PlaceOf(conn);
  }

  /// <summary>
  /// The direct lane the database's place is read on (#2910), resolved when it is first needed. Without one (a store
  /// built without the driver's registration, or a driver that registers no lanes) the place is read on the
  /// coordination connection.
  /// </summary>
  internal Func<IStamperDataSource?>? DirectPlace { get; init; }

  /// <summary>
  /// The host (lower-cased) and database a connection names. Npgsql reports no host for a connection without a live
  /// connector, which an opened connection always has; an empty host is then compared rather than a null dereferenced.
  /// </summary>
  /// <param name="conn">The connection.</param>
  /// <returns>The host and the database.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:PlaceOf_AConnectionWithoutAConnector_HasAnEmptyHostAsync</tests>
  internal static (string Host, string Database) PlaceOf(NpgsqlConnection conn) =>
    ((conn.Host ?? string.Empty).ToLowerInvariant(), conn.Database);

  /// <inheritdoc />
  public async Task<EnvironmentBinding?> ReadBindingAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand($"SELECT {BINDING_COLUMNS} FROM wh_environment_binding WHERE kind = 'bound'", conn);
    return await _readBindingAsync(cmd, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<EnvironmentBinding> BindAsync(EnvironmentBinding binding, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(binding);
    return await _writeBindingAsync("wh_bind_environment", binding, null, cancellationToken).ConfigureAwait(false)
      ?? throw new InvalidOperationException("wh_bind_environment returned no bound row.");
  }

  /// <inheritdoc />
  public async Task RebindAsync(EnvironmentBinding binding, string reason, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(binding);
    _ = await _writeBindingAsync("wh_rebind_environment", binding, reason, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<EnvironmentBinding?> ReadProvisionalAsync(EnvironmentIdentity current, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(current);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      $"SELECT {BINDING_COLUMNS} FROM wh_environment_binding WHERE kind = 'provisional' AND db_host = @db_host AND db_name = @db_name "
      + "AND environment_id IS NOT DISTINCT FROM @environment_id", conn);
    cmd.Parameters.AddWithValue("db_host", current.DatabaseHost ?? string.Empty);
    cmd.Parameters.AddWithValue("db_name", current.DatabaseName ?? string.Empty);
    cmd.Parameters.Add(_text("environment_id", current.EnvironmentId));
    return await _readBindingAsync(cmd, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<EnvironmentBinding> RecordProvisionalAsync(EnvironmentBinding provisional, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(provisional);
    return await _writeBindingAsync("wh_record_provisional_binding", provisional, null, cancellationToken).ConfigureAwait(false)
      ?? throw new InvalidOperationException("wh_record_provisional_binding returned no provisional row.");
  }

  private async Task<EnvironmentBinding?> _writeBindingAsync(
      string function, EnvironmentBinding binding, string? reason, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    var arguments = "@binding_id, @db_host, @db_name, @broker_namespace, @environment_id, @bound_at, @bound_by"
      + (reason is null ? string.Empty : ", @reason");
    var sql = reason is null
      ? $"SELECT {BINDING_COLUMNS} FROM {function}({arguments})"
      : $"SELECT {function}({arguments})";
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("binding_id", binding.BindingId);
    cmd.Parameters.AddWithValue("db_host", binding.Identity.DatabaseHost ?? string.Empty);
    cmd.Parameters.AddWithValue("db_name", binding.Identity.DatabaseName ?? string.Empty);
    cmd.Parameters.Add(_text("broker_namespace", binding.Identity.BrokerNamespace));
    cmd.Parameters.Add(_text("environment_id", binding.Identity.EnvironmentId));
    cmd.Parameters.AddWithValue("bound_at", binding.BoundAt);
    cmd.Parameters.AddWithValue("bound_by", binding.BoundBy);
    if (reason is not null) {
      cmd.Parameters.AddWithValue(nameof(reason), reason);
      _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      return null;
    }
    return await _readBindingAsync(cmd, cancellationToken).ConfigureAwait(false);
  }

  private static NpgsqlParameter _text(string name, string? value) =>
    new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

  private static async Task<EnvironmentBinding?> _readBindingAsync(WhizbangNpgsqlCommand cmd, CancellationToken cancellationToken) {
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new EnvironmentBinding(
      reader.GetGuid(0),
      new EnvironmentIdentity(
        reader.GetString(1), reader.GetString(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4)),
      reader.GetFieldValue<DateTimeOffset>(5),
      reader.GetString(6));
  }

  /// <summary>Opens a connection the way every other write of the store does (#2714: the dry-run ledger's writer).</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The open connection.</returns>
  internal Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) => _openAsync(cancellationToken);

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback()).WithAppliedSearchPath();
    var plan = NotificationConnectionPlan.ForCoordination(_notificationDataSource(), resolution);
    if (!plan.IsAvailable) {
      throw new InvalidOperationException(
        "No database connection is available for the operating state; the state stays unresolved and messaging stays held.");
    }
    return await plan.OpenAsync(cancellationToken).ConfigureAwait(false);
  }
}
