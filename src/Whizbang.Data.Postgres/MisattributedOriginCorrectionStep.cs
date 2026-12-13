// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>What one misattributed-origin correction cycle did.</summary>
/// <param name="Batches">The batches it applied.</param>
/// <param name="Corrected">Stored events it re-attributed to their owner.</param>
/// <param name="Status"><c>caught-up</c>, <c>budget</c> (the cycle's batch budget ran out first), or
/// <c>skipped (...)</c>.</param>
/// <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Step_CorrectsInBoundedBatches_AndResumesFromItsCursorAsync</tests>
public readonly record struct MisattributedOriginCorrectionResult(int Batches, long Corrected, string Status) {
  /// <summary>
  /// #3047: stored events of this service's own lane that the cycle returned to the known service their first hop names,
  /// events an earlier release's lane return took for this service's own.
  /// </summary>
  /// <docs>resilience/stream-integrity#another-services-events-leave-the-local-lane-together</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Step_ReturnsAnotherServicesEventsFromTheLocalLane_OncePerOwnershipMapAsync</tests>
  public long ReturnedToWriters { get; init; }
}

/// <summary>
/// The maintenance step that re-attributes stored events recorded under an origin that does not own their type (#2116).
/// A redelivery bundle names the service that answered it as every child's origin, so a service that answered with events
/// it had only received made consumers store another service's events under its own name. The owner's lane then counts
/// short and the answerer's long, and repair can never heal the bucket: the owner's redelivery is skipped as a duplicate.
/// </summary>
/// <remarks>
/// <para>
/// The step walks the event store by commit sequence (<c>wh_integrity_origin_correction_window</c>, migration 346), a batch
/// of <see cref="StreamIntegrityOptions.ReattributionBatchSize"/> rows at a time and each batch its own transaction. For the
/// types a batch holds under an origin it asks this service's ownership map (<see cref="IntegrityDomainOwnership"/>, built
/// from the domains other services announce on their checkpoints) for each type's owner, through the same rule as the
/// receive path (<see cref="MisattributedOrigin"/>). The SQL (<c>wh_integrity_correct_origins</c>) gives every row the
/// known origin its first hop names, else its type's owner (#2867), when that is not the origin it is recorded under, with no origin sequence (the owner's next redelivery fills it), moves its
/// digest through the shared fold, refolds the wrong origin's sealed epochs and re-arms both lanes' ledger buckets. It
/// never deletes an event. Each correction is logged at Warning per type, wrong origin and owner, and counted on
/// <see cref="StreamIntegrityMetrics.MisattributedOriginsCorrected"/>.
/// </para>
/// <para>
/// It runs in the maintenance cycle, so it is idle-gated and runs only on the maintainer turn, at most
/// <see cref="StreamIntegrityOptions.MaxReattributionBatchesPerPass"/> batches per cycle. The cursor is durable and moves
/// by compare-and-swap; the window holds the cursor row for its batch's transaction, so a second instance waits instead
/// of repeating the batch, and the walk resumes across restarts. A changed
/// ownership map rewalks from the start, so history reaches an owner learned later. A store with no known owner costs
/// one read of the claims table per cycle. <see cref="StreamIntegrityOptions.ReattributionEnabled"/> set to
/// <see langword="false"/> turns it off together with the re-attribution of pre-origin history.
/// </para>
/// <para>
/// #3047: each cycle then returns, once per ownership map, the events of this service's own lane that another service
/// wrote: for the local-lane types another service owns, every row whose first hop names a known service other than this
/// one goes to that service's lane, in one transaction (<c>wh_integrity_return_to_writers</c>, migration 1276), at most
/// <see cref="StreamIntegrityOptions.ReattributionBatchSize"/> rows, so the history leaves together in one rewrite. An
/// earlier release's lane return took such events for this service's own; the re-attribution walk had passed them and
/// would revisit them only window by window. The map's fingerprint is kept in <c>wh_settings</c> once a pass moves fewer
/// rows than its bound, and the pass does nothing again until the map changes.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class MisattributedOriginCorrectionStep : IHeavyMaintenanceStep {
  private const string CAUGHT_UP = "caught-up";
  private const string BUDGET = "budget";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each correction at Warning.</param>
  public MisattributedOriginCorrectionStep(ILogger logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:FromServices_AndItsArguments_AreCheckedAsync</tests>
  public static MisattributedOriginCorrectionStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new MisattributedOriginCorrectionStep(
      services.GetService<ILogger<MisattributedOriginCorrectionStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "misattributed-origin-correction";

  /// <inheritdoc />
  /// <remarks>
  /// A pass re-walks the store's history a batch at a time, and a migration that sends the walk back to the start makes
  /// every database re-walk at once after an upgrade; it runs only under the server-wide admission (#2913, #2914).
  /// </remarks>
  public string HeavyWorkKind => "origin-correction";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    await CorrectAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through
  /// <see cref="PostgresArchiveConnection"/>, bounds and the switch come from <see cref="StreamIntegrityOptions"/>, and this
  /// service's own owned domains from <see cref="RoutingOptions"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle did.</returns>
  public async Task<MisattributedOriginCorrectionResult> CorrectAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    if (!options.ReattributionEnabled) {
      const string OFF = "skipped (Whizbang:StreamIntegrity:ReattributionEnabled=false)";
      LogSkipped(_logger, OFF);
      return new MisattributedOriginCorrectionResult(0, 0, OFF);
    }
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var ownership = new IntegrityDomainOwnership(await _claimsAsync(database, prefix, cancellationToken).ConfigureAwait(false));
    if (ownership.GetOwners().Count == 0) {
      const string NO_OWNERS = "skipped (no service has announced an owned domain)";
      LogSkipped(_logger, NO_OWNERS);
      return new MisattributedOriginCorrectionResult(0, 0, NO_OWNERS);
    }
    var ownedDomains = services.GetService<IOptions<RoutingOptions>>()?.Value.OwnedDomains ?? new HashSet<string>();
    var walk = new Walk(prefix, ownership.Fingerprint([.. ownedDomains]), Math.Max(1, options.ReattributionBatchSize), ownership, ownedDomains,
      services.GetService<StreamIntegrityMetrics>());
    var batches = 0;
    long corrected = 0;
    var walked = BUDGET;
    while (batches < options.MaxReattributionBatchesPerPass) {
      var (status, count) = await _batchAsync(database, walk, cancellationToken).ConfigureAwait(false);
      if (status != BUDGET) {
        walked = status;
        break;
      }
      batches++;
      corrected += count;
    }
    var returned = await _returnToWritersAsync(database, walk, cancellationToken).ConfigureAwait(false);
    return new MisattributedOriginCorrectionResult(batches, corrected, walked) { ReturnedToWriters = returned };
  }

  /// <summary>
  /// #3069: the local-lane rows one return pass reads, as a multiple of the batch size: the pass moves at most a batch of
  /// them and reads at most this many, whatever the lane's size.
  /// </summary>
  internal const int RETURN_PAGE_FACTOR = 10;

  /// <summary>#3047: the wh_settings key under which the ownership map's fingerprint is kept once the return is done.</summary>
  internal const string RETURNED_TO_WRITERS_KEY = "integrity_returned_to_writers_fingerprint";

  /// <summary>
  /// #3047: once per ownership map, the local-lane rows of the types another service owns whose first hop names a known
  /// service other than this one go to that service's lane, together (<see cref="_localLaneTypesAsync"/> for the types; the
  /// owner of each comes from the same rule the walk uses).
  /// </summary>
  private async Task<long> _returnToWritersAsync(PostgresArchiveConnection database, Walk walk, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using (var mark = new WhizbangNpgsqlCommand($"SELECT setting_value FROM {walk.Prefix}wh_settings WHERE setting_key = $1", connection)) {
      mark.Parameters.AddWithValue(RETURNED_TO_WRITERS_KEY);
      if (await mark.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string == walk.Fingerprint) {
        return 0;
      }
    }
    var types = await _localLaneTypesAsync(connection, walk.Prefix, cancellationToken).ConfigureAwait(false);
    string[] targets = [.. types.Where(t => MisattributedOrigin.TrueOwner(t, Guid.Empty, walk.Ownership, walk.OwnedDomains) is not null)];
    long returned = 0;
    // #3069: one page of the local lane per pass (wh_integrity_return_to_writers_page), from a cursor kept with the map's
    // fingerprint, so the pass costs its page whatever the lane's size; the return is done once the lane is read through.
    var readThrough = targets.Length == 0;
    if (targets.Length > 0) {
      await using var move = new WhizbangNpgsqlCommand(
        "SELECT event_type, writer_service_id, returned_count, read_through " +
        $"FROM {walk.Prefix}wh_integrity_return_to_writers_page($1, $2, $3, $4)", connection);
      move.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = targets });
      move.Parameters.AddWithValue(walk.BatchSize);
      move.Parameters.AddWithValue(walk.BatchSize * RETURN_PAGE_FACTOR);
      move.Parameters.AddWithValue(walk.Fingerprint);
      await using var reader = await move.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        readThrough = reader.GetBoolean(3);
        if (reader.IsDBNull(0)) {
          continue;
        }
        var count = reader.GetInt32(2);
        returned += count;
        walk.Metrics?.MisattributedOriginsCorrected.Add(count);
        LogReturnedToWriter(_logger, count, reader.GetString(0), reader.GetGuid(1));
      }
    }
    if (readThrough) {
      await using var done = new WhizbangNpgsqlCommand($"""
        INSERT INTO {walk.Prefix}wh_settings (setting_key, setting_value, value_type, description)
        VALUES ($1, $2, 'string', 'the ownership map under which the return of other services'' events from the local lane completed (#3047)')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
        """, connection);
      done.Parameters.AddWithValue(RETURNED_TO_WRITERS_KEY);
      done.Parameters.AddWithValue(walk.Fingerprint);
      _ = await done.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return returned;
  }

  private sealed record Walk(
    string Prefix, string Fingerprint, int BatchSize, IntegrityDomainOwnership Ownership, IReadOnlyCollection<string> OwnedDomains,
    StreamIntegrityMetrics? Metrics);

  private static async Task<List<IntegrityDomainClaim>> _claimsAsync(
      PostgresArchiveConnection database, string prefix, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT domain, owner_service_id, owner_service_name FROM {prefix}wh_integrity_domain_claims", connection);
    var claims = new List<IntegrityDomainClaim>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      claims.Add(new IntegrityDomainClaim { Domain = reader.GetString(0), OwnerServiceId = reader.GetGuid(1), OwnerServiceName = reader.GetString(2) });
    }
    return claims;
  }

  // One batch, one transaction: the window, each of its types' owners from the map, the correction. Returns BUDGET when it
  // applied a batch and the walk may continue.
  private async Task<(string Status, long Corrected)> _batchAsync(
      PostgresArchiveConnection database, Walk walk, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    long after, through;
    string[] types;
    await using (var window = new WhizbangNpgsqlCommand(
      $"SELECT after_commit_sequence, through_commit_sequence, event_types FROM {walk.Prefix}wh_integrity_origin_correction_window($1, $2)",
      connection, transaction)) {
      window.Parameters.AddWithValue(walk.Fingerprint);
      window.Parameters.AddWithValue(walk.BatchSize);
      await using var reader = await window.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      (after, through, types) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<string[]>(2));
    }
    if (through <= after) {
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      return (CAUGHT_UP, 0);
    }
    var targets = types
      .Select(t => (Type: t, Owner: MisattributedOrigin.TrueOwner(t, Guid.Empty, walk.Ownership, walk.OwnedDomains)))
      .Where(t => t.Owner is not null)
      .ToList();
    await using var correct = new WhizbangNpgsqlCommand(
      $"SELECT advanced, event_type, from_origin, to_owner, corrected_count FROM {walk.Prefix}wh_integrity_correct_origins($1, $2, $3, $4)",
      connection, transaction);
    correct.Parameters.AddWithValue(after);
    correct.Parameters.AddWithValue(through);
    correct.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = targets.Select(t => t.Type).ToArray() });
    correct.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = targets.Select(t => t.Owner!.Value).ToArray() });
    long corrected = 0;
    await using (var reader = await correct.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        // The window holds the cursor for this transaction, so the correction always advances it (column 0).
        if (reader.IsDBNull(1)) {
          continue;
        }
        var count = reader.GetInt32(4);
        corrected += count;
        walk.Metrics?.MisattributedOriginsCorrected.Add(count);
        LogCorrected(_logger, count, reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3), after, through);
      }
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return (BUDGET, corrected);
  }

  /// <summary>
  /// #3047: the local lane's event types: those of its closed epochs and of its rows above them, the bound read first so the
  /// rows above it are one range of <c>idx_event_store_commit_sequence</c>; before any local epoch closed, those of its
  /// stream buckets.
  /// </summary>
  private static async Task<List<string>> _localLaneTypesAsync(NpgsqlConnection connection, string prefix, CancellationToken cancellationToken) {
    long? tailFrom;
    await using (var frontier = new WhizbangNpgsqlCommand(
      $"SELECT (f.closed_through_epoch + 1) * f.epoch_width FROM {prefix}wh_digest_epoch_frontiers f WHERE f.origin_service_id = $1",
      connection)) {
      frontier.Parameters.AddWithValue(Guid.Empty);
      tailFrom = await frontier.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?;
    }
    await using var local = new WhizbangNpgsqlCommand(tailFrom is null
      ? $"SELECT DISTINCT s.event_type::text FROM {prefix}wh_stream_digests s WHERE s.origin_service_id = $1"
      : $"""
        SELECT d.event_type::text FROM {prefix}wh_digest_epochs d WHERE d.origin_service_id = $1
        UNION
        SELECT es.event_type::text FROM {prefix}wh_event_store es WHERE es.commit_sequence >= $2 AND es.origin_service_id IS NULL
        """, connection);
    local.Parameters.AddWithValue(Guid.Empty);
    if (tailFrom is long from) {
      local.Parameters.AddWithValue(from);
    }
    var types = new List<string>();
    await using var reader = await local.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      types.Add(reader.GetString(0));
    }
    return types;
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property (count, type, wrong origin, owner, batch range).")]
  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Re-attributed {Count} stored event(s) of type {EventType} from origin {FromOrigin} to {Owner}, the known origin " +
              "their first hop names or else the type's owner (commit sequences {After} to {Through}); their origin sequence is " +
              "cleared until that origin fills it (#2116, #2867)")]
  static partial void LogCorrected(ILogger logger, int count, string eventType, Guid fromOrigin, Guid owner, long after, long through);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Returned {Count} stored event(s) of type {EventType} from this service's own lane to {Writer}, the known service " +
              "their first hop names; an earlier release's lane return had taken them for this service's own (#3047)")]
  static partial void LogReturnedToWriter(ILogger logger, int count, string eventType, Guid writer);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Misattributed-origin correction {Status}")]
  static partial void LogSkipped(ILogger logger, string status);
}
