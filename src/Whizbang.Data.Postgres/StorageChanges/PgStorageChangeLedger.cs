// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.StorageChanges;

/// <summary>
/// The storage change ledger in the service's own database (#3241; migration 1870): each source's saved position
/// (<c>wh_storage_change_cursors</c>) and the provider ids it dispatched (<c>wh_storage_change_dispatched</c>), saved with
/// the changes' events by one call of <c>wh_save_storage_changes</c>, which is one transaction. Registered by both Postgres
/// drivers in place of the in-process ledger.
/// </summary>
/// <remarks>
/// One function rather than a transaction the caller holds open: the drivers' coordinators do not store on a connection
/// they are given (Dapper's opens its own), so a transaction spanning their calls would need one more seam in each, while
/// the function stores through <c>store_outbox_messages</c> and <c>store_inbox_messages</c> on either, as <c>commit_handler_result</c> does.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangeLedgerTests.cs</tests>
public sealed class PgStorageChangeLedger : IStorageChangeLedger {
  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<ICoordinationDataSource?> _notificationDataSource;
  private readonly ILogger<PgStorageChangeLedger>? _logger;
  private readonly WorkCoordinatorMetrics? _metrics;

  /// <summary>Creates the ledger over the driver's connection.</summary>
  /// <param name="options">The notification options, which name the connection.</param>
  /// <param name="configuration">The configuration the connection string is read from.</param>
  /// <param name="connectionStringFallback">The driver's connection string, when it has one.</param>
  /// <param name="notificationDataSource">The driver's data source, when it has one.</param>
  /// <param name="logger">Logs a retried save and a failed ring.</param>
  /// <param name="metrics">Counts what the store refuses.</param>
  public PgStorageChangeLedger(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      ICoordinationDataSource? notificationDataSource = null,
      ILogger<PgStorageChangeLedger>? logger = null,
      WorkCoordinatorMetrics? metrics = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource, logger, metrics) {
  }

  internal PgStorageChangeLedger(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      Func<INotificationConnectionStringFallback?> connectionStringFallback,
      Func<ICoordinationDataSource?> notificationDataSource,
      ILogger<PgStorageChangeLedger>? logger,
      WorkCoordinatorMetrics? metrics) {
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    _connectionStringFallback = connectionStringFallback;
    _notificationDataSource = notificationDataSource;
    _logger = logger;
    _metrics = metrics;
  }

  /// <inheritdoc />
  public async Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_read_storage_change_cursor(@source)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyCollection<string>> FindDispatchedAsync(
      string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT * FROM wh_find_dispatched_storage_changes(@source, @ids)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    cmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = providerEventIds.ToArray() });
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var found = new List<string>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      found.Add(reader.GetString(0));
    }
    return found;
  }

  /// <inheritdoc />
  /// <remarks>One statement, so one transaction: a connection lost at any point of it leaves all of the save or nothing.</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangeSaveTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangeSaveTests.cs</tests>
  public Task<StorageChangeSaveResult> SaveAsync(
      StorageChangeSave save, Func<CancellationToken, Task> storeMessages, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(save);
    var json = JsonContextRegistry.CreateCombinedOptions();
    var messages = JsonSerializer.Serialize(save.Messages.ToArray(), json.GetTypeInfo(typeof(OutboxMessage[])));
    var handledHere = JsonSerializer.Serialize(save.InboxMessages.ToArray(), json.GetTypeInfo(typeof(InboxMessage[])));
    return PostgresDeadlockRetry.ExecuteAsync(async () => {
      await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
      // #2937: the store says in its own response whether it queued a doorbell; it is rung once the save committed.
      using var doorbells = DoorbellRinger.Watch(conn);
      var result = await _saveAsync(conn, save, messages, handledHere, cancellationToken).ConfigureAwait(false);
      _ = await doorbells.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken).ConfigureAwait(false);
      return result;
    }, logger: _logger, cancellationToken: cancellationToken);
  }

  private async Task<StorageChangeSaveResult> _saveAsync(
      NpgsqlConnection conn, StorageChangeSave save, string messages, string handledHere, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(new WhizbangNpgsqlCommand(
      "SELECT outcome, already_dispatched FROM wh_save_storage_changes(@source, @read, @next, @ids, @at, @messages, @inbox, @now, @partitions)", conn));
    cmd.Parameters.AddWithValue(SOURCE, save.Source);
    cmd.Parameters.Add(new NpgsqlParameter("read", NpgsqlDbType.Text) { Value = (object?)save.ReadPosition ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("next", NpgsqlDbType.Text) { Value = (object?)save.NextPosition ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = save.ProviderEventIds.ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = save.DispatchedAt });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(messages), NpgsqlDbType.Jsonb) { Value = messages });
    cmd.Parameters.Add(new NpgsqlParameter("inbox", NpgsqlDbType.Jsonb) { Value = handledHere });
    cmd.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = DateTimeOffset.UtcNow });
    cmd.Parameters.AddWithValue("partitions", save.PartitionCount);
    // #2832: a handler's emission whose derived id another emission holds is dead-lettered by the store and counted here.
    using var collisions = DerivedIdCollisionNotices.Watch(conn, _metrics, _logger);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    // The function returns exactly one row.
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return reader.GetString(0) switch {
      "saved" => StorageChangeSaveResult.Saved,
      "position_moved" => StorageChangeSaveResult.PositionMoved,
      _ => new StorageChangeSaveResult(StorageChangeSaveOutcome.AlreadyDispatched, await reader.GetFieldValueAsync<string[]>(1, cancellationToken).ConfigureAwait(false)),
    };
  }

  /// <inheritdoc />
  public async Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_forget_dispatched_storage_changes(@source, @before)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(before), NpgsqlDbType.TimestampTz) { Value = before });
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
  }

  private const string SOURCE = "source";

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback()).WithAppliedSearchPath();
    var plan = NotificationConnectionPlan.ForCoordination(_notificationDataSource(), resolution);
    if (!plan.IsAvailable) {
      throw new InvalidOperationException(
        "No database connection is available for the storage change ledger, so the reader can neither resume nor tell a "
        + "change it already dispatched. Configure the driver's connection.");
    }
    return await plan.OpenAsync(cancellationToken).ConfigureAwait(false);
  }
}
