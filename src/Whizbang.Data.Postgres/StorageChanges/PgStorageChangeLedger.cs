// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT


using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Notifications;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.StorageChanges;

/// <summary>
/// The storage change ledger in the service's own database (#3241; migration 1600): each source's saved position
/// (<c>wh_storage_change_cursors</c>) and the provider ids it dispatched (<c>wh_storage_change_dispatched</c>), so a
/// restart, or another instance taking a source over, resumes where the last reader left and a change delivered again is
/// not dispatched again. Registered by both Postgres drivers in place of the in-process ledger.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangeLedgerTests.cs</tests>
public sealed class PgStorageChangeLedger : IStorageChangeLedger {
  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<ICoordinationDataSource?> _notificationDataSource;

  /// <summary>Creates the ledger over the driver's connection.</summary>
  /// <param name="options">The notification options, which name the connection.</param>
  /// <param name="configuration">The configuration the connection string is read from.</param>
  /// <param name="connectionStringFallback">The driver's connection string, when it has one.</param>
  /// <param name="notificationDataSource">The driver's data source, when it has one.</param>
  public PgStorageChangeLedger(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      ICoordinationDataSource? notificationDataSource = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource) {
  }

  internal PgStorageChangeLedger(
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
  public async Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_read_storage_change_cursor(@source)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
  }

  /// <inheritdoc />
  public async Task SaveCursorAsync(string source, string cursor, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_save_storage_change_cursor(@source, @position)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    cmd.Parameters.AddWithValue("position", cursor);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
  public async Task MarkDispatchedAsync(string source, string providerEventId, DateTimeOffset dispatchedAt, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_mark_storage_change_dispatched(@source, @id, @at)", conn);
    cmd.Parameters.AddWithValue(SOURCE, source);
    cmd.Parameters.AddWithValue("id", providerEventId);
    cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = dispatchedAt });
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
