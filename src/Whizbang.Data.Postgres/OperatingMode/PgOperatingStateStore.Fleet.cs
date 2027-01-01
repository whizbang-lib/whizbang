// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>The fleet-state view in this database (#2713, migration 871), shared by every instance of the service.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingFleetSqlTests.cs</tests>
public sealed partial class PgOperatingStateStore : IOperatingFleetStore {
  private const string RECORD_CHANGED =
    "INSERT INTO wh_operating_fleet_instances AS i (service, instance_id, mode, source, since, last_request_id, fleet_sequence, reported_at) "
    + "VALUES (@service, @instance_id, @mode, @source, @at, @request_id, @fleet_sequence, @at) "
    + "ON CONFLICT (service, instance_id) DO UPDATE SET "
    + "since = CASE WHEN i.mode = EXCLUDED.mode THEN i.since ELSE EXCLUDED.since END, mode = EXCLUDED.mode, source = EXCLUDED.source, "
    + "last_request_id = EXCLUDED.last_request_id, fleet_sequence = GREATEST(i.fleet_sequence, EXCLUDED.fleet_sequence), "
    + "reported_at = EXCLUDED.reported_at WHERE i.reported_at <= EXCLUDED.reported_at";

  private const string RECORD_ANSWER =
    "INSERT INTO wh_operating_fleet_answers (request_id, service, instance_id, rejected) VALUES (@request_id, @service, @instance_id, @rejected) "
    + "ON CONFLICT DO NOTHING";

  private const string RECORD_REQUEST =
    "INSERT INTO wh_operating_fleet_requests (request_id, fleet_sequence, target_mode, services) "
    + "VALUES (@request_id, @fleet_sequence, @target_mode, @services) "
    + "ON CONFLICT (request_id) DO UPDATE SET fleet_sequence = EXCLUDED.fleet_sequence, target_mode = EXCLUDED.target_mode, "
    + "services = EXCLUDED.services";

  /// <inheritdoc />
  public async Task RecordAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(operatingModeEvent);
    var (sql, parameters) = operatingModeEvent switch {
      OperatingModeChanged changed => (changed.RequestId is null ? RECORD_CHANGED : RECORD_CHANGED + "; " + RECORD_ANSWER, _changed(changed)),
      OperatingModeChangeRequested requested => (RECORD_REQUEST, _requested(requested)),
      OperatingModeChangeRejected rejected => (RECORD_ANSWER, _answer(rejected.RequestId, rejected.Service, rejected.Instance, rejected: true)),
      // A fence event changes nothing in the view.
      _ => (null, []),
    };
    if (sql is null) {
      return;
    }
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn);
    cmd.Parameters.AddRange(parameters);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<OperatingFleetInstance>> ReadInstancesAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT service, instance_id, mode, source, since, last_request_id, fleet_sequence, reported_at FROM wh_operating_fleet_instances "
      + "ORDER BY lower(service), instance_id", conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var instances = new List<OperatingFleetInstance>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      instances.Add(new OperatingFleetInstance(
        reader.GetString(0), reader.GetGuid(1), reader.GetString(2), Enum.Parse<OperatingStateSource>(reader.GetString(3)),
        reader.GetFieldValue<DateTimeOffset>(4),
        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(5),
        reader.GetInt64(6), reader.GetFieldValue<DateTimeOffset>(7)));
    }
    return instances;
  }

  /// <inheritdoc />
  public async Task<OperatingFleetRequest?> ReadRequestAsync(Guid requestId, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "SELECT fleet_sequence, target_mode, services FROM wh_operating_fleet_requests WHERE request_id = @request_id; "
      + "SELECT service, instance_id, rejected FROM wh_operating_fleet_answers WHERE request_id = @request_id ORDER BY service, instance_id",
      conn);
    cmd.Parameters.AddWithValue(REQUEST_ID_PARAMETER, requestId);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    var heard = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var sequence = heard ? reader.GetInt64(0) : long.MaxValue;
    var target = heard ? reader.GetString(1) : string.Empty;
    var services = heard && !await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? reader.GetFieldValue<string[]>(2) : null;
    _ = await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
    var answers = new List<OperatingFleetAnswer>();
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      answers.Add(new OperatingFleetAnswer(reader.GetString(0), reader.GetGuid(1), reader.GetBoolean(2)));
    }
    // An answer heard before its request stands under a request of unknown sequence, as the in-process view keeps it.
    return heard || answers.Count > 0 ? new OperatingFleetRequest(requestId, sequence, target, services, answers) : null;
  }

  private static NpgsqlParameter[] _changed(OperatingModeChanged changed) => [
    new("service", changed.Service),
    new("instance_id", changed.Instance),
    new("mode", changed.To),
    new("source", changed.Source.ToString()),
    new("at", changed.OccurredAt),
    new(REQUEST_ID_PARAMETER, NpgsqlDbType.Uuid) { Value = (object?)changed.RequestId ?? DBNull.Value },
    new("fleet_sequence", changed.FleetSequence),
    new("rejected", false),
  ];

  private static NpgsqlParameter[] _requested(OperatingModeChangeRequested requested) => [
    new(REQUEST_ID_PARAMETER, requested.RequestId),
    new("fleet_sequence", requested.FleetSequence),
    new("target_mode", requested.TargetMode),
    new("services", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = (object?)requested.Services?.ToArray() ?? DBNull.Value },
  ];

  private static NpgsqlParameter[] _answer(Guid requestId, string service, Guid instance, bool rejected) => [
    new(REQUEST_ID_PARAMETER, requestId),
    new(nameof(service), service),
    new("instance_id", instance),
    new(nameof(rejected), rejected),
  ];
}
