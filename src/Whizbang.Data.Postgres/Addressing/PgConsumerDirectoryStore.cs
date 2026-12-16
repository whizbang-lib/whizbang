// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Addressing;
using Whizbang.Core.Notifications;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.Addressing;

/// <summary>
/// The consumer directory in the service's own database (#2847, D4; migration 931): the instances' keep sets, the
/// service's own set, and every entry heard in the handshake. Every rule (union of live instances, dwell on the
/// database clock, the change reported to the one rebuild that made it, newest generation wins) is the SQL's, so
/// instances on different hosts agree.
/// Registered by both Postgres drivers in place of the in-process store.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs</tests>
public sealed class PgConsumerDirectoryStore : IConsumerDirectoryStore {
  private const string SERVICE_NAME_PARAMETER = "service_name";
  private const string KIND_PARAMETER = "kind";
  private const string HASH_PARAMETER = "keep_set_hash";
  private const string LEVEL_PARAMETER = "protocol_level";

  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<ICoordinationDataSource?> _notificationDataSource;

  /// <summary>Creates the store over the driver's connection.</summary>
  /// <param name="options">The notification options, which name the connection.</param>
  /// <param name="configuration">The configuration the connection string is read from.</param>
  /// <param name="connectionStringFallback">The driver's connection string, when it has one.</param>
  /// <param name="notificationDataSource">The driver's data source, when it has one.</param>
  public PgConsumerDirectoryStore(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      ICoordinationDataSource? notificationDataSource = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource) {
  }

  internal PgConsumerDirectoryStore(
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
  public async Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(keepSet);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_register_keep_set(@instance_id, @service_name, @fingerprint, @types, @namespaces, @protocol_level)", conn);
    cmd.Parameters.AddWithValue("instance_id", keepSet.InstanceId);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, keepSet.ServiceName);
    cmd.Parameters.AddWithValue("fingerprint", keepSet.KeepSet.Fingerprint);
    cmd.Parameters.Add(_textArray("types", keepSet.KeepSet.Types));
    cmd.Parameters.Add(_textArray("namespaces", keepSet.KeepSet.Namespaces));
    cmd.Parameters.AddWithValue(LEVEL_PARAMETER, keepSet.ProtocolLevel);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT generation, changed, protocol_level, types, namespaces, shrink_due_in FROM wh_build_service_keep_set(@service_name, @dwell)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    cmd.Parameters.AddWithValue("dwell", shrinkDwell);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ServiceKeepSet(serviceName, reader.GetInt64(0), reader.GetBoolean(1), reader.GetInt32(2),
      KeepSet.Create(reader.GetFieldValue<string[]>(3), reader.GetFieldValue<string[]>(4)),
      await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<TimeSpan>(5));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT kind, name, since_last_kept FROM wh_read_keep_set_members(@service_name)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var members = new List<KeepSetMember>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      members.Add(new KeepSetMember(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<TimeSpan>(2)));
    }
    return members;
  }

  /// <inheritdoc />
  public async Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(entry);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_record_consumer_directory_entry(@service_name, @kind, @generation, @keep_set_hash, @protocol_level, @types, @namespaces, @complete)",
      conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, entry.ServiceName);
    cmd.Parameters.AddWithValue(KIND_PARAMETER, entry.Kind);
    cmd.Parameters.AddWithValue("generation", entry.Generation);
    cmd.Parameters.AddWithValue(HASH_PARAMETER, entry.KeepSetHash);
    cmd.Parameters.AddWithValue(LEVEL_PARAMETER, entry.ProtocolLevel);
    cmd.Parameters.Add(_textArray("types", entry.Types));
    cmd.Parameters.Add(_textArray("namespaces", entry.Namespaces));
    cmd.Parameters.AddWithValue("complete", entry.Complete);
    return ScalarResult.IsTrue(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc />
  /// <remarks>#3067: kept in <c>wh_service_integrity_capabilities</c> (migration 1309) under the name as the handshake
  /// normalizes it, where the placed-child re-ask reads it for the origin of that name.</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnAnnouncementRecordedByTheDirectoryStore_SurvivesARestartAsync</tests>
  public async Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_record_service_integrity_level(@service_name, @level, now())", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, Whizbang.Core.Routing.CommandInboxNaming.NormalizeServiceName(serviceName));
    cmd.Parameters.AddWithValue(nameof(level), level);
    _ = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<HeldHashComparison> NoteHeardAsync(
      string serviceName, string kind, string keepSetHash, int protocolLevel, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT wh_note_consumer_directory_heard(@service_name, @kind, @keep_set_hash, @protocol_level)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    cmd.Parameters.AddWithValue(KIND_PARAMETER, kind);
    cmd.Parameters.AddWithValue(HASH_PARAMETER, keepSetHash);
    cmd.Parameters.AddWithValue(LEVEL_PARAMETER, protocolLevel);
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch {
      "matches" => HeldHashComparison.Matches,
      "differs" => HeldHashComparison.Differs,
      _ => HeldHashComparison.Unknown,
    };
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT service_name, kind, generation, keep_set_hash, protocol_level, types, namespaces, complete, heard_ago "
      + "FROM wh_load_consumer_directory()", conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var entries = new List<ConsumerDirectoryEntry>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      entries.Add(new ConsumerDirectoryEntry(
        reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetInt32(4),
        reader.GetFieldValue<string[]>(5), reader.GetFieldValue<string[]>(6), reader.GetBoolean(7), reader.GetFieldValue<TimeSpan>(8)));
    }
    return entries;
  }

  /// <inheritdoc />
  public async Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand("SELECT wh_retire_consumer_directory_entry(@service_name)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    return ScalarResult.IsTrue(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  private static NpgsqlParameter _textArray(string name, IReadOnlyList<string> values) =>
    new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback()).WithAppliedSearchPath();
    var plan = NotificationConnectionPlan.ForCoordination(_notificationDataSource(), resolution);
    if (!plan.IsAvailable) {
      throw new InvalidOperationException(
        "No database connection is available for the consumer directory; publishes stay on broadcast until one is.");
    }
    return await plan.OpenAsync(cancellationToken).ConfigureAwait(false);
  }
}
