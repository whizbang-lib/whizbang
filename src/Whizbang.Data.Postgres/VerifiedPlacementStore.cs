// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #2979: the events of one (tenant, type, epoch) to verify a placement of: held from the origin without a position it can
/// give, in a proven stream, between positioned neighbours of that epoch.
/// </summary>
/// <param name="TenantScope">The tenant the digests key them under (empty when unscoped).</param>
/// <param name="EventType">Their type.</param>
/// <param name="Epoch">The epoch of the origin's lane both neighbours of each sit in.</param>
/// <param name="EpochWidth">The lane's epoch width.</param>
/// <param name="EventIds">The events.</param>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs</tests>
public sealed record VerifiedPlacementGroup(string TenantScope, string EventType, long Epoch, long EpochWidth, IReadOnlyList<Guid> EventIds);

/// <summary>#2979: an origin's type-level answer that may answer a verification ask.</summary>
/// <param name="RequestId">The request id it echoes.</param>
/// <param name="OriginServiceId">The answering origin.</param>
/// <param name="Since">Its window start.</param>
/// <param name="Until">Its window end (exclusive).</param>
/// <param name="Digests">Its (tenant, type) digests.</param>
/// <param name="Whole">Whether it is the whole answer (one chunk).</param>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs</tests>
public sealed record VerifiedPlacementAnswer(Guid RequestId, Guid OriginServiceId, long Since, long Until,
  IReadOnlyList<StreamDigest> Digests, bool Whole);

/// <summary>#2979: what a verification answer settled.</summary>
/// <param name="Outcome"><see cref="VerifiedPlacementStore.PLACED"/>, <see cref="VerifiedPlacementStore.NOT_VERIFIED"/>,
/// <c>nothing_left</c> or <c>elsewhere</c>.</param>
/// <param name="TenantScope">The asked bucket's tenant.</param>
/// <param name="EventType">Its type.</param>
/// <param name="Epoch">The asked epoch.</param>
/// <param name="Placed">The events placed.</param>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs</tests>
public sealed record VerifiedPlacementOutcome(string Outcome, string TenantScope, string EventType, long Epoch, int Placed);

/// <summary>
/// #2979: the database side of verified placement (migration 1176): the proofs a table-level stream compare records, the
/// types to prove, the candidate groups, the asks, and the settlement of an answer.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class VerifiedPlacementStore {
  /// <summary>The outcome of an answer that verified its epoch: the events were placed.</summary>
  public const string PLACED = "placed";

  /// <summary>The outcome of an answer that did not verify its epoch: nothing was placed, and the epoch stays reported.</summary>
  public const string NOT_VERIFIED = "not_verified";

  private readonly PostgresArchiveConnection _database;
  private readonly string _prefix;

  /// <summary>Creates the store over the service's own database.</summary>
  /// <param name="database">How to reach it.</param>
  public VerifiedPlacementStore(PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(database);
    _database = database;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>
  /// Records the buckets a table-level stream compare found equal to the origin's, where this service's stored bucket has
  /// that digest and holds an event the origin answered unknown (<c>wh_verified_placement_record_proofs</c>).
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="matched">The origin's digests of the buckets that matched.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The buckets recorded as proven.</returns>
  public async Task<int> RecordProofsAsync(Guid originServiceId, IReadOnlyList<StreamDigest> matched, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(matched);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_verified_placement_record_proofs($1, $2, $3, $4, $5, $6, $7)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = matched.Select(d => d.TenantScope ?? string.Empty).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = matched.Select(d => d.EventType).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = matched.Select(d => d.StreamId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = matched.Select(d => d.DigestLo).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = matched.Select(d => d.DigestHi).ToArray() });
    command.Parameters.AddWithValue(now);
    return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// The types to ask the origin's stored stream buckets of, each marked asked; one asked after
  /// <paramref name="reaskBefore"/> is not offered (<c>wh_verified_placement_unproven_types</c>).
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="unknownAnswers">The unknown answers that make an event a candidate.</param>
  /// <param name="reaskBefore">A type asked after this is not asked again.</param>
  /// <param name="now">The clock.</param>
  /// <param name="limit">The most types.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The types.</returns>
  public async Task<IReadOnlyList<string>> UnprovenTypesAsync(Guid originServiceId, int unknownAnswers, DateTimeOffset reaskBefore,
      DateTimeOffset now, int limit, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_type FROM {_prefix}wh_verified_placement_unproven_types($1, $2, $3, $4, $5)", connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.AddWithValue(unknownAnswers);
    command.Parameters.AddWithValue(reaskBefore);
    command.Parameters.AddWithValue(now);
    command.Parameters.AddWithValue(limit);
    var types = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      types.Add(reader.GetString(0));
    }
    return types;
  }

  /// <summary>The groups of events to verify a placement of (<c>wh_verified_placement_candidates</c>).</summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="unknownAnswers">The unknown answers that make an event a candidate.</param>
  /// <param name="settledBefore">An event received at or after this is still settling, and waits.</param>
  /// <param name="askedBefore">A group asked after this waits for its answer.</param>
  /// <param name="failedBefore">A group that did not verify after this waits.</param>
  /// <param name="limit">The most groups.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The groups, lowest epoch first.</returns>
  public async Task<IReadOnlyList<VerifiedPlacementGroup>> CandidatesAsync(Guid originServiceId, int unknownAnswers,
      DateTimeOffset settledBefore, DateTimeOffset askedBefore, DateTimeOffset failedBefore, int limit,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT scope_tenant, event_type, epoch_id, epoch_width, event_ids FROM {_prefix}wh_verified_placement_candidates($1, $2, $3, $4, $5, $6)",
      connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.AddWithValue(unknownAnswers);
    command.Parameters.AddWithValue(settledBefore);
    command.Parameters.AddWithValue(askedBefore);
    command.Parameters.AddWithValue(failedBefore);
    command.Parameters.AddWithValue(limit);
    var groups = new List<VerifiedPlacementGroup>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      groups.Add(new VerifiedPlacementGroup(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3),
        reader.GetFieldValue<Guid[]>(4)));
    }
    return groups;
  }

  /// <summary>Records a verification ask before it is sent (<c>wh_verified_placement_ask</c>).</summary>
  /// <param name="requestId">The ask's request id, which its answer echoes.</param>
  /// <param name="originServiceId">The origin asked.</param>
  /// <param name="group">What it verifies.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes once recorded.</returns>
  public async Task RecordAskAsync(Guid requestId, Guid originServiceId, VerifiedPlacementGroup group, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(group);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_verified_placement_ask($1, $2, $3, $4, $5, $6, $7, $8)", connection);
    command.Parameters.AddWithValue(requestId);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.AddWithValue(group.TenantScope);
    command.Parameters.AddWithValue(group.EventType);
    command.Parameters.AddWithValue(group.Epoch);
    command.Parameters.AddWithValue(group.EpochWidth);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = group.EventIds.ToArray() });
    command.Parameters.AddWithValue(now);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Settles a type-level answer that may be a verification answer (<c>wh_verified_placement_settle</c>): places the asked
  /// events when the epoch's fold here with them placed equals the origin's digest exactly.
  /// </summary>
  /// <param name="answer">The answer.</param>
  /// <param name="settleSeconds">The audit settle window, in seconds.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What it settled, or null when the answer is not a verification answer.</returns>
  public async Task<VerifiedPlacementOutcome?> SettleAsync(VerifiedPlacementAnswer answer, int settleSeconds, DateTimeOffset now,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(answer);
    var digests = answer.Digests;
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT outcome, scope_tenant, event_type, epoch_id, placed FROM {_prefix}wh_verified_placement_settle($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)",
      connection);
    command.Parameters.AddWithValue(answer.RequestId);
    command.Parameters.AddWithValue(answer.OriginServiceId);
    command.Parameters.AddWithValue(answer.Since);
    command.Parameters.AddWithValue(answer.Until);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = digests.Select(d => d.TenantScope ?? string.Empty).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = digests.Select(d => d.EventType).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = digests.Select(d => d.DigestLo).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = digests.Select(d => d.DigestHi).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = digests.Select(d => d.EventCount).ToArray() });
    command.Parameters.AddWithValue(answer.Whole);
    command.Parameters.AddWithValue(settleSeconds);
    command.Parameters.AddWithValue(now);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new VerifiedPlacementOutcome(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4))
      : null;
  }
}
