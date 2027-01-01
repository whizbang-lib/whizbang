// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The Postgres <see cref="IFanOutLateApplyRewinds"/> (#2622, #2651): one call of
/// <c>wh_rewind_fan_out_rows_applied_late</c> (migration 790) per fan-out. It finds the rows the event targets that folded a
/// newer own event, by the key column's index, and rewinds each from its first own event committed after the foreign
/// event; and, for an event received out of its producer's order, rewinds the rows it reaches from before the applied
/// fan-out it precedes in that order, so the live row comes out as its replay.
/// </summary>
/// <param name="database">The service's database.</param>
/// <param name="time">The clock the rewind flags are stamped with; null for the system clock.</param>
/// <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:ARowPastTheFanOut_IsRewoundFromItsFirstEventAfterIt_AndNoOtherRowIsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:AFanOutReceivedBeforeOneItFollows_RewindsTheRowsThatTookBoth_FromTheirLastEventBeforeItAsync</tests>
public sealed class PostgresFanOutLateApplyRewinds(PostgresArchiveConnection database, TimeProvider? time) : IFanOutLateApplyRewinds {
  private readonly PostgresArchiveConnection _database = database ?? throw new ArgumentNullException(nameof(database));
  private readonly TimeProvider _time = time ?? TimeProvider.System;

  /// <summary>
  /// The host's fan-outs (<c>GetPerspectiveFanOutEntries</c>), which the EF Core driver passes. A fan-out received out of
  /// its producer's order is compared with the applied fan-outs of every type its perspective fans out to the same model,
  /// as a replay folds them; with none listed, with those of the fan-out's own type alone.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:OnlyAnAppliedFanOutOfTheTypesFromTheSameProducerThatFollowsIt_RewindsAsync</tests>
  public IReadOnlyList<PerspectiveFanOutEntry> FanOuts { get; init; } = [];

  /// <inheritdoc/>
  public async Task<int> RewindRowsAppliedLateAsync(
      PerspectiveFanOutEntry fanOut, Guid streamId, string tenantId, Guid eventId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(fanOut);
    ArgumentNullException.ThrowIfNull(tenantId);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT " + PgIdentifier.Qualify(_database.Schema, "wh_rewind_fan_out_rows_applied_late")
      + "(@table, @key, @perspective, @stream, @tenant, @event, @now, @types)", connection);
    command.Parameters.AddWithValue("table", fanOut.TableName);
    command.Parameters.AddWithValue("key", fanOut.KeyColumn);
    command.Parameters.AddWithValue("perspective", fanOut.PerspectiveName);
    command.Parameters.AddWithValue("stream", streamId);
    command.Parameters.AddWithValue("tenant", tenantId);
    command.Parameters.AddWithValue("event", eventId);
    command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = _time.GetUtcNow() });
    command.Parameters.Add(new NpgsqlParameter("types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = _typesOf(fanOut) });
    return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // The event types a replay of the fan-out's rows folds from a key's stream: every type the perspective fans out to the
  // model, and the fan-out's own, in the form the event store names them.
  private string[] _typesOf(PerspectiveFanOutEntry fanOut) =>
    [.. FanOuts
      .Where(f => f.PerspectiveType == fanOut.PerspectiveType && f.ModelType == fanOut.ModelType)
      .Select(static f => f.EventType)
      .Append(fanOut.EventType)
      .Select(TypeNameFormatter.Format)
      .Distinct(StringComparer.Ordinal)];
}
