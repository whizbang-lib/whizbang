// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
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
/// service's fleet keep set and window, and every entry heard. Every rule (union of live instances, dwell on the
/// database clock, one claim per window, newest generation wins) is the SQL's, so instances on different hosts agree.
/// Registered by both Postgres drivers in place of the in-process store.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs</tests>
public sealed class PgConsumerDirectoryStore : IConsumerDirectoryStore {
  private const string SERVICE_NAME_PARAMETER = "service_name";

  private readonly WhizbangNotificationOptions _options;
  private readonly IConfiguration _configuration;
  private readonly Func<INotificationConnectionStringFallback?> _connectionStringFallback;
  private readonly Func<INotificationDataSource?> _notificationDataSource;

  /// <summary>Creates the store over the driver's connection.</summary>
  /// <param name="options">The notification options, which name the connection.</param>
  /// <param name="configuration">The configuration the connection string is read from.</param>
  /// <param name="connectionStringFallback">The driver's connection string, when it has one.</param>
  /// <param name="notificationDataSource">The driver's data source, when it has one.</param>
  public PgConsumerDirectoryStore(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      INotificationConnectionStringFallback? connectionStringFallback = null,
      INotificationDataSource? notificationDataSource = null)
    : this(options, configuration, () => connectionStringFallback, () => notificationDataSource) {
  }

  internal PgConsumerDirectoryStore(
      IOptions<WhizbangNotificationOptions> options,
      IConfiguration configuration,
      Func<INotificationConnectionStringFallback?> connectionStringFallback,
      Func<INotificationDataSource?> notificationDataSource) {
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    _connectionStringFallback = connectionStringFallback;
    _notificationDataSource = notificationDataSource;
  }

  /// <inheritdoc />
  public async Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(keepSet);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand(
      "SELECT wh_register_keep_set(@instance_id, @service_name, @fingerprint, @types, @namespaces, @protocol_level)", conn);
    cmd.Parameters.AddWithValue("instance_id", keepSet.InstanceId);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, keepSet.ServiceName);
    cmd.Parameters.AddWithValue("fingerprint", keepSet.KeepSet.Fingerprint);
    cmd.Parameters.Add(_textArray("types", keepSet.KeepSet.Types));
    cmd.Parameters.Add(_textArray("namespaces", keepSet.KeepSet.Namespaces));
    cmd.Parameters.AddWithValue("protocol_level", keepSet.ProtocolLevel);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<ServiceKeepSetEntry?> ClaimAdvertisementAsync(
      string serviceName, TimeSpan interval, TimeSpan shrinkDwell, bool force, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand(
      "SELECT generation, protocol_level, types, namespaces FROM wh_claim_keep_set_advertisement(@service_name, @interval, @dwell, @force)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    cmd.Parameters.AddWithValue(nameof(interval), interval);
    cmd.Parameters.AddWithValue("dwell", shrinkDwell);
    cmd.Parameters.AddWithValue(nameof(force), force);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      return null;
    }
    return new ServiceKeepSetEntry(serviceName, reader.GetInt64(0), reader.GetInt32(1),
      KeepSet.Create(reader.GetFieldValue<string[]>(2), reader.GetFieldValue<string[]>(3)));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand("SELECT kind, name, since_last_kept FROM wh_read_keep_set_members(@service_name)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var members = new List<KeepSetMember>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      members.Add(new KeepSetMember(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<TimeSpan>(2)));
    }
    return members;
  }

  /// <inheritdoc />
  public async Task<bool> RecordAdvertisementAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(advertisement);
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand(
      "SELECT wh_record_consumer_directory_advertisement(@service_name, @generation, @protocol_level, @types, @namespaces, "
      + "@addressed_topics, @applied, @complete)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, advertisement.ServiceName);
    cmd.Parameters.AddWithValue("generation", advertisement.Generation);
    cmd.Parameters.AddWithValue("protocol_level", advertisement.ProtocolLevel);
    cmd.Parameters.Add(_textArray("types", advertisement.Types));
    cmd.Parameters.Add(_textArray("namespaces", advertisement.Namespaces));
    cmd.Parameters.Add(_textArray("addressed_topics", advertisement.AddressedTopics));
    cmd.Parameters.Add(new NpgsqlParameter("applied", NpgsqlDbType.Jsonb) { Value = _appliedJson(advertisement.Applied) });
    cmd.Parameters.AddWithValue("complete", advertisement.Complete);
    return ScalarResult.IsTrue(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand(
      "SELECT service_name, generation, protocol_level, types, namespaces, addressed_topics, applied::text, complete, heard_ago "
      + "FROM wh_load_consumer_directory()", conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var entries = new List<ConsumerDirectoryEntry>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      entries.Add(new ConsumerDirectoryEntry(
        reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetFieldValue<string[]>(3), reader.GetFieldValue<string[]>(4),
        reader.GetFieldValue<string[]>(5), _applied(reader.GetString(6)), reader.GetBoolean(7), reader.GetFieldValue<TimeSpan>(8)));
    }
    return entries;
  }

  /// <inheritdoc />
  public async Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand("SELECT wh_retire_consumer_directory_entry(@service_name)", conn);
    cmd.Parameters.AddWithValue(SERVICE_NAME_PARAMETER, serviceName);
    return ScalarResult.IsTrue(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<string>> RetireSilentAsync(TimeSpan silentFor, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new NpgsqlCommand("SELECT service FROM wh_retire_silent_consumer_directory_entries(@silent_for) AS service", conn);
    cmd.Parameters.AddWithValue("silent_for", silentFor);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var retired = new List<string>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      retired.Add(reader.GetString(0));
    }
    return retired;
  }

  private static NpgsqlParameter _textArray(string name, IReadOnlyList<string> values) =>
    new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };

  /// <summary>The acknowledgments as a JSON array of {service, generation}: written by hand, no reflection.</summary>
  private static string _appliedJson(IReadOnlyList<ConsumerDirectoryAck> applied) {
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartArray();
      foreach (var ack in applied) {
        writer.WriteStartObject();
        writer.WriteString("service", ack.Service);
        writer.WriteNumber("generation", ack.Generation);
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
    }
    return Encoding.UTF8.GetString(buffer.ToArray());
  }

  private static IReadOnlyList<ConsumerDirectoryAck> _applied(string json) {
    var element = JsonElement.Parse(json);
    return [.. element.EnumerateArray().Select(a => new ConsumerDirectoryAck(a.GetProperty("service").GetString()!, a.GetProperty("generation").GetInt64()))];
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback()).WithAppliedSearchPath();
    var plan = NotificationConnectionPlan.Create(_notificationDataSource(), resolution);
    if (!plan.IsAvailable) {
      throw new InvalidOperationException(
        "No database connection is available for the consumer directory; publishes stay on broadcast until one is.");
    }
    return await plan.OpenAsync(cancellationToken).ConfigureAwait(false);
  }
}
