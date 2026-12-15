// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>What one cycle of the stamp prune did (#3028 D4).</summary>
/// <param name="Batches">The batches it ran, each one transaction.</param>
/// <param name="Pruned">The stamps it deleted.</param>
/// <param name="Prunable">The prunable stamps it found: those it deleted and those left in the stream it stopped in.</param>
/// <param name="TotalEstimate">The stamps' estimated total, as the planner counts them.</param>
/// <param name="OldestHeldAge">How long ago the oldest apply still holding a stamp was applied, or null when none holds one.</param>
/// <param name="Status"><c>ok</c> (its pass reached the last stream) or <c>budget</c> (the cycle's batches were spent).</param>
/// <param name="AbsencesPruned">The closed, caught-up absence records it deleted below their records' floors (#3028 A.7).</param>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs</tests>
public readonly record struct CollectiveStampPruneResult(
  int Batches, long Pruned, long Prunable, long TotalEstimate, TimeSpan? OldestHeldAge, string Status, long AbsencesPruned = 0);

/// <summary>
/// The maintenance step that prunes collective stamps below their records' replay floors (#3028 D4, bounds rows 8 and 9).
/// A stamp is kept while a replay of its record can start below it, because that replay folds it; once the stream's
/// history below a floor is gone (its archive deleted), no replay starts below the floor, and the stamps the floor
/// snapshot already holds are deleted. A stamp above the floor is never deleted.
/// </summary>
/// <remarks>
/// <para>
/// Bounded: each batch (<c>wh_prune_collective_stamps</c>, one transaction) deletes at most
/// <see cref="CollectiveDefaults.StampPruneBatchSize"/> stamps and reads at most as many stream ledger rows, and a cycle runs at
/// most <see cref="CollectiveDefaults.StampPruneMaxBatchesPerCycle"/> batches. The walk resumes at its cursor
/// (<c>wh_settings collective_stamp_prune_cursor</c>) and starts over when it reaches the last stream.
/// </para>
/// <para>
/// Each cycle sets the gauges <c>whizbang.collective.stamps.total</c>, <c>.prunable</c> and
/// <c>.oldest_above_floor_age</c> and counts <c>whizbang.collective.stamps.pruned</c>. An age that keeps growing means
/// floors do not advance: stamps grow with every collective until history is archived and its archive deleted.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFloorTests.cs:AnArchiveDeletion_MakesTheRowsStampsPrunableAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class CollectiveStampPruneStep : IMaintenanceStep {
  private const string STATUS_OK = "ok";
  private const string STATUS_BUDGET = "budget";

  private readonly ILogger _logger;
  private readonly TimeProvider _time;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs what each cycle pruned.</param>
  public CollectiveStampPruneStep(ILogger<CollectiveStampPruneStep> logger) : this((ILogger)logger, TimeProvider.System) { }

  /// <summary>Creates the step over any logger and clock, for tests and the harness.</summary>
  internal CollectiveStampPruneStep(ILogger logger, TimeProvider time) {
    ArgumentNullException.ThrowIfNull(logger);
    ArgumentNullException.ThrowIfNull(time);
    _logger = logger;
    _time = time;
  }

  /// <summary>The step as a driver registers it: the host's logger and clock, or none.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_IsMadeFromAHostWithNoLogging_UsesTheDefaults_AndRefusesNoServicesOrNoPassAsync</tests>
  public static CollectiveStampPruneStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new CollectiveStampPruneStep(
      services.GetService<ILogger<CollectiveStampPruneStep>>() ?? (ILogger)NullLogger<CollectiveStampPruneStep>.Instance,
      services.GetService<TimeProvider>() ?? TimeProvider.System);
  }

  /// <inheritdoc />
  public string Name => "collective-stamp-prune";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await PruneAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle and says what it did.</summary>
  /// <param name="services">The cycle's services: the database through <see cref="PostgresArchiveConnection"/>, and
  /// <see cref="CollectiveDefaults"/> and <see cref="PerspectiveMetrics"/> when registered.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle did.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync</tests>
  public Task<CollectiveStampPruneResult> PruneAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    return PruneAsync(
      PostgresArchiveConnection.For(services),
      services.GetService<CollectiveDefaults>() ?? new CollectiveDefaults(),
      services.GetService<PerspectiveMetrics>(),
      cancellationToken);
  }

  /// <summary>Runs one cycle over <paramref name="database"/> within <paramref name="defaults"/>' budget.</summary>
  internal async Task<CollectiveStampPruneResult> PruneAsync(
      PostgresArchiveConnection database, CollectiveDefaults defaults, PerspectiveMetrics? metrics, CancellationToken cancellationToken) {
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    var (batches, pruned, absences, left, done) = (0, 0L, 0L, 0L, false);
    while (!done && batches < defaults.StampPruneMaxBatchesPerCycle) {
      (var batch, var batchAbsences, left, done) = await _batchAsync(connection, prefix, defaults.StampPruneBatchSize, cancellationToken).ConfigureAwait(false);
      pruned += batch;
      absences += batchAbsences;
      batches++;
    }
    var (total, oldest) = await _statsAsync(connection, prefix, cancellationToken).ConfigureAwait(false);
    TimeSpan? age = oldest is { } appliedAt ? _time.GetUtcNow() - appliedAt : null;
    var prunable = pruned + left;
    if (metrics is not null) {
      metrics.CollectiveStampsPruned.Add(pruned);
      metrics.SetCollectiveStamps(total, prunable, age is { } held ? (long)held.TotalSeconds : 0);
    }
    if (pruned > 0) {
      LogPruned(_logger, pruned, batches, done ? STATUS_OK : STATUS_BUDGET);
    }
    return new CollectiveStampPruneResult(batches, pruned, prunable, total, age, done ? STATUS_OK : STATUS_BUDGET, absences);
  }

  private static async Task<(long Pruned, long Absences, long Left, bool Done)> _batchAsync(
      NpgsqlConnection connection, string prefix, int limit, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT pruned, absences_pruned, left_in_stream, done FROM {prefix}wh_prune_collective_stamps($1)", connection);
    command.Parameters.AddWithValue(limit);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetBoolean(3));
  }

  private static async Task<(long Total, DateTimeOffset? OldestHeld)> _statsAsync(
      NpgsqlConnection connection, string prefix, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT total_estimate, oldest_held_applied_at FROM {prefix}wh_collective_stamp_stats()", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0),
      await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(1));
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Pruned {Pruned} collective stamp(s) below their records' replay floors in {Batches} batch(es): {Status} (#3028)")]
  static partial void LogPruned(ILogger logger, long pruned, int batches, string status);
}
