// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Reads the scheduled erasures that have not fired from the temporal engine's own table, <c>wh_schedules</c> (#3009):
/// the Active schedules whose key is a scheduled erasure's. Nothing is kept beside the schedules, so a listed erasure is
/// exactly one the engine will fire, and one that fired or was canceled is not listed. Shared by both drivers.
/// </summary>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ScheduledErasureTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the schema prefix is formatted in, quoted. Every value is a bound parameter.")]
public sealed class PostgresPendingSubjectErasureCatalog(
    Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema = null) : IPendingSubjectErasureCatalog {
  private const short STATUS_ACTIVE = 0;
  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));
  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<PendingSubjectErasure>> ListAsync(Guid? subject, CancellationToken cancellationToken = default) =>
    // starts_with, not LIKE: a key holds no pattern. Active schedules only: the partial index of the due poll.
    _readAsync(
      "starts_with(schedule_key, $2)",
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = SubjectErasureSchedule.KeyPrefixOf(subject) }, cancellationToken);

  /// <inheritdoc />
  public async ValueTask<PendingSubjectErasure?> FindAsync(Guid id, CancellationToken cancellationToken = default) {
    var found = await _readAsync("schedule_id = $2", new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id }, cancellationToken)
      .ConfigureAwait(false);
    return found.Count > 0 ? found[0] : null;
  }

  private async ValueTask<IReadOnlyList<PendingSubjectErasure>> _readAsync(string filter, NpgsqlParameter value, CancellationToken cancellationToken) {
    await using var connection = await _open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"""
      SELECT schedule_id, event_data::text, next_fire_at
      FROM {_prefix}wh_schedules
      WHERE status = {STATUS_ACTIVE} AND event_type = $1 AND {filter}
      ORDER BY next_fire_at, schedule_id
      """, connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = SubjectErasureSchedule.EventType });
    command.Parameters.Add(value);
    List<PendingSubjectErasure> pending = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var target = SubjectErasureSchedule.TargetOf(reader.GetString(1));
      pending.Add(new PendingSubjectErasure(
        reader.GetGuid(0), target.Subject, target.DataClass, target.Purpose, reader.GetFieldValue<DateTimeOffset>(2)));
    }
    return pending;
  }
}
