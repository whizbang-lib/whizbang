// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// <see cref="ILegacyCompositeChildren"/> over the service's own Postgres store (#3184, migration 1400), for both drivers.
/// The identification reads <c>wh_legacy_composite_children</c> under <see cref="LegacyCompositeChildOptions"/>; the
/// cleanup is an <see cref="IIntegrityExclusions"/> request selecting <see cref="IntegrityUnresolvedKinds.LegacyDuplicates"/>:
/// a dry run unless asked to apply, and otherwise queued for <see cref="IntegrityExclusionStep"/>, so it goes through the
/// exclusion path's bounded batches, audit log and reversal.
/// </summary>
/// <docs>resilience/legacy-composite-children</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class PostgresLegacyCompositeChildren : ILegacyCompositeChildren {
  private readonly PostgresArchiveConnection _database;
  private readonly IIntegrityExclusions _exclusions;
  private readonly LegacyCompositeChildOptions _options;
  private readonly OriginPositionFillOptions _fill;
  private readonly ILogger _logger;
  private readonly string _prefix;

  /// <summary>Creates the legacy children over the service's store.</summary>
  /// <param name="database">How to reach the store.</param>
  /// <param name="exclusions">The exclusion path the cleanup goes through.</param>
  /// <param name="options">The integrity options; <see cref="StreamIntegrityOptions.LegacyCompositeChildren"/> is read, and
  /// <see cref="StreamIntegrityOptions.OriginPositionFill"/> says when a waiting child is asked again.</param>
  /// <param name="logger">Logs each cleanup.</param>
  public PostgresLegacyCompositeChildren(PostgresArchiveConnection database, IIntegrityExclusions exclusions,
      StreamIntegrityOptions options, ILogger logger) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(exclusions);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(logger);
    _database = database;
    _exclusions = exclusions;
    _options = options.LegacyCompositeChildren;
    _fill = options.OriginPositionFill;
    _logger = logger;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Builds the legacy children from a host's services, as both drivers register them.</summary>
  /// <param name="services">The host's services; the store connection and the exclusions are required.</param>
  /// <returns>The legacy children.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.cs:ThePostgresDriver_RegistersTheLegacyChildrenAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.cs:FromServices_ReadsTheHostsOptions_AndLogsToTheHostsLoggerAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.cs:FromServices_WithNoOptionsOrLogger_UsesTheDefaultsAsync</tests>
  public static PostgresLegacyCompositeChildren FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PostgresLegacyCompositeChildren(
      services.GetRequiredService<PostgresArchiveConnection>(),
      services.GetRequiredService<IIntegrityExclusions>(),
      services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions(),
      services.GetService<ILogger<PostgresLegacyCompositeChildren>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public async Task<LegacyCompositeChildReport> IdentifyAsync(Guid? originServiceId = null, CancellationToken cancellationToken = default) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT origin_service_id, tenant_scope, event_type, state, event_count, sample_event_ids, truncated, next_ask_at " +
      $"FROM {_prefix}wh_legacy_composite_children($1, $2, $3, $4, $5, $6)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)originServiceId ?? DBNull.Value });
    command.Parameters.AddWithValue(_options.MaxRowsRead);
    command.Parameters.AddWithValue(_options.SampleSize);
    // #3244: the fill's own backoff, so a waiting group says when it is next asked.
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = _fill.UnknownRecheckAfter });
    command.Parameters.AddWithValue(_fill.UnknownAnswersBeforeResolution);
    command.Parameters.AddWithValue(_fill.UnknownRecheckBackoffFactor);
    List<LegacyCompositeChildCount> counts = [];
    // #3267: each origin is read to its own bound, and every row says whether its origin's read stopped there.
    var truncated = false;
    var truncatedOrigins = new SortedSet<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      // An earlier definition's row that says only that a read stopped names no origin.
      if (reader.GetBoolean(6)) {
        truncated = true;
        if (!reader.IsDBNull(0)) {
          _ = truncatedOrigins.Add(reader.GetGuid(0));
        }
      }
      // A row with no state only says a read stopped at its bound; a state a newer release names is left out (#3184).
      if (reader.IsDBNull(3) || !TryParseState(reader.GetString(3), out var state)) {
        continue;
      }
      counts.Add(new LegacyCompositeChildCount(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), state, reader.GetInt64(4),
        reader.GetFieldValue<Guid[]>(5)) {
        NextAskAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
      });
    }
    return new LegacyCompositeChildReport { Counts = counts, Truncated = truncated, TruncatedOrigins = [.. truncatedOrigins] };
  }

  /// <inheritdoc />
  public async Task<LegacyDuplicateCleanupResult> ClearDuplicatesAsync(
      LegacyDuplicateCleanupRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    var result = await _exclusions.ExcludeAsync(new IntegrityExclusionRequest {
      Reason = request.Reason,
      RequestedBy = request.RequestedBy,
      DryRun = !request.Apply,
      Selection = new IntegrityExclusionSelection {
        OriginServiceId = request.OriginServiceId,
        Unresolved = IntegrityUnresolvedKinds.LegacyDuplicates,
      },
    }, cancellationToken).ConfigureAwait(false);
    if (request.Apply) {
      LogQueued(_logger, request.OriginServiceId, request.RequestedBy, request.Reason, result.RequestId);
    } else {
      var wouldExclude = result.Outcomes.Where(o => o.Outcome == "marked").Sum(o => o.Count);
      LogReported(_logger, wouldExclude, request.OriginServiceId, request.RequestedBy, result.Capped);
    }
    return new LegacyDuplicateCleanupResult {
      Applied = request.Apply,
      RequestId = result.RequestId,
      Capped = result.Capped,
      Outcomes = result.Outcomes,
    };
  }

  /// <summary>The state the identification's SQL names, or false for one this release does not know.</summary>
  /// <param name="name">The state as the SQL names it.</param>
  /// <param name="state">The state.</param>
  /// <returns>Whether the name is a state this release knows.</returns>
  internal static bool TryParseState(string name, out LegacyCompositeChildState state) => _states.TryGetValue(name, out state);

  // The states the SQL names. A table, not a string switch: a switch of many string cases compiles to length and character
  // dispatch whose fall-through outcomes no name can take, so the one decision left is whether the name is known.
  private static readonly FrozenDictionary<string, LegacyCompositeChildState> _states =
    new Dictionary<string, LegacyCompositeChildState>(StringComparer.Ordinal) {
      ["placed"] = LegacyCompositeChildState.Placed,
      ["excluded"] = LegacyCompositeChildState.Excluded,
      ["eligible_duplicate"] = LegacyCompositeChildState.EligibleDuplicate,
      ["waiting"] = LegacyCompositeChildState.Waiting,
      ["awaiting_operator"] = LegacyCompositeChildState.AwaitingOperator,
      // #3267: held under an older id with no composite's structure, and answered unknown by the origin.
      ["unknown_to_origin"] = LegacyCompositeChildState.UnknownToOrigin,
    }.ToFrozenDictionary(StringComparer.Ordinal);

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Legacy duplicate cleanup queued as integrity exclusion request {RequestId} (origin {OriginServiceId}), asked by " +
              "'{RequestedBy}': {Reason}. The maintenance step excludes the legacy composite children whose stream holds the " +
              "origin's copy in bounded batches; unexclude by the request id to reverse it (#3184)")]
  static partial void LogQueued(ILogger logger, Guid? originServiceId, string requestedBy, string reason, Guid? requestId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Legacy duplicate cleanup report (origin {OriginServiceId}), asked by '{RequestedBy}': {Count} legacy composite " +
              "child(ren) would be excluded now (capped: {Capped}); nothing was changed. Apply it to exclude them (#3184)")]
  static partial void LogReported(ILogger logger, int count, Guid? originServiceId, string requestedBy, bool capped);
}
