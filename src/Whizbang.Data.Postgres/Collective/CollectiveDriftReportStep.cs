// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// One change the drift report found (#3028 addendum A.5): a collective handler whose code changed, or the collective
/// defaults (<see cref="EntryKey"/> empty), with the recorded applies decided under the earlier one.
/// </summary>
/// <param name="EntryKey">The handler's entry key, or empty for the defaults.</param>
/// <param name="Applies">How many recorded applies were counted, up to the cap.</param>
/// <param name="AtLeast">Whether the count reached <see cref="CollectiveDefaults.DriftReportCountCap"/>, so there are at least that many.</param>
/// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:AChangedHandler_IsReportedOnce_WithACappedCountAsync</tests>
public sealed record CollectiveDrift(string EntryKey, long Applies, bool AtLeast);

/// <summary>
/// The startup drift report (#3028 addendum A.5, bounds row 14): compares each collective handler's code fingerprint
/// (<see cref="CollectiveApplyEntry.HandlerHash"/>) and the fingerprint of today's collective defaults with the values it
/// stored the last time, logs one line for each that changed with the number of recorded applies decided under the earlier
/// one (one count each, capped, reported as "at least" at the cap), and stores today's. A changed handler is a warning, a
/// changed default is information; neither changes a recorded decision, which only a recapture re-decides. The first sight
/// of a handler is stored without a report. It runs on the maintenance cycle, so the first cycle after a deploy reports the
/// change once for the fleet, and every later cycle finds nothing changed.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:AChangedHandler_IsReportedOnce_WithACappedCountAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only identifiers quoted by PgIdentifier are formatted in; every value is a bound parameter.")]
public sealed partial class CollectiveDriftReportStep : IMaintenanceStep {
  /// <summary>The entry key the defaults' fingerprint is stored under.</summary>
  public const string DEFAULTS_KEY = "";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Where the report goes.</param>
  public CollectiveDriftReportStep(ILogger<CollectiveDriftReportStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Creates the step from the scope's services.</summary>
  /// <param name="services">The scope.</param>
  /// <returns>The step.</returns>
  public static CollectiveDriftReportStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new CollectiveDriftReportStep(
      services.GetService<ILogger<CollectiveDriftReportStep>>() ?? NullLogger<CollectiveDriftReportStep>.Instance);
  }

  /// <inheritdoc/>
  public string Name => "collective-drift-report";

  /// <inheritdoc/>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await ReportAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Compares, reports and stores, as <see cref="RunAsync"/> does, and returns what changed.</summary>
  /// <param name="services">The scope: the database, the handlers and the defaults.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each change found, the defaults last.</returns>
  public async Task<IReadOnlyList<CollectiveDrift>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var defaults = services.GetService<CollectiveDefaults>() ?? CollectiveDefaults.BuiltIn();
    var current = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var entry in services.GetCollectiveApplyEntries().Where(static e => e.HandlerHash is not null)) {
      current[entry.EntryKey] = entry.HandlerHash!;
    }
    current[DEFAULTS_KEY] = DefaultsFingerprint(defaults);

    var table = PgIdentifier.Qualify(database.Schema, CollectiveTables.HANDLER_FINGERPRINTS);
    var progress = PgIdentifier.Qualify(database.Schema, CollectiveTables.APPLY_PROGRESS);
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    var stored = new Dictionary<string, string>(StringComparer.Ordinal);
    await using (var read = new WhizbangNpgsqlCommand($"SELECT entry_key, fingerprint FROM {table}", connection)) {
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        stored[reader.GetString(0)] = reader.GetString(1);
      }
    }
    var changed = current.Where(c => stored.TryGetValue(c.Key, out var before) && !string.Equals(before, c.Value, StringComparison.Ordinal))
      .Select(static c => c.Key).OrderBy(static k => k.Length == 0).ThenBy(static k => k, StringComparer.Ordinal).ToList();
    var drifts = new List<CollectiveDrift>(changed.Count);
    foreach (var key in changed) {
      // One capped count per change: the applies of the handler, or, for the defaults, every apply that recorded options.
      await using var count = new WhizbangNpgsqlCommand(
        $"SELECT count(*) FROM (SELECT 1 FROM {progress} WHERE options IS NOT NULL AND (@key = '' OR entry_key = @key) LIMIT @cap) t",
        connection);
      count.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = key });
      count.Parameters.Add(new NpgsqlParameter("cap", NpgsqlDbType.Integer) { Value = defaults.DriftReportCountCap });
      var applies = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      var drift = new CollectiveDrift(key, applies, applies >= defaults.DriftReportCountCap);
      drifts.Add(drift);
      var counted = (drift.AtLeast ? "at least " : string.Empty) + applies.ToString(CultureInfo.InvariantCulture);
      if (key.Length == 0) {
        LogDefaultsChanged(_logger, counted);
      } else {
        LogHandlerChanged(_logger, key, counted);
      }
    }
    if (changed.Count > 0 || current.Keys.Any(k => !stored.ContainsKey(k))) {
      await using var write = new WhizbangNpgsqlCommand(
        $"INSERT INTO {table} (entry_key, fingerprint) SELECT * FROM unnest(@keys, @prints) "
        + "ON CONFLICT (entry_key) DO UPDATE SET fingerprint = EXCLUDED.fingerprint, recorded_at = NOW() "
        + $"WHERE {table}.fingerprint <> EXCLUDED.fingerprint", connection);
      write.Parameters.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = current.Keys.ToArray() });
      write.Parameters.Add(new NpgsqlParameter("prints", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = current.Values.ToArray() });
      await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return drifts;
  }

  /// <summary>
  /// The fingerprint of the defaults' coverage, as lowercase hex: the semantic part an apply's options fingerprint covers
  /// (the three treatments), so a change of batch size or timeout, which never changes a result, is not a drift.
  /// </summary>
  /// <param name="defaults">The defaults.</param>
  /// <returns>64 hex characters.</returns>
  public static string DefaultsFingerprint(CollectiveDefaults defaults) {
    ArgumentNullException.ThrowIfNull(defaults);
    return Convert.ToHexStringLower(new ResolvedCollectiveOptions(
      ResolvedCollectiveOptions.CURRENT_VERSION, defaults.SoftDeletedRows, defaults.ArchivedRows, defaults.EvictedRows, 0, null).Fingerprint());
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Collective handler {EntryKey} changed since the last start; {Applies} recorded applies were decided by the earlier code. Their decisions stand; a recapture re-decides them, and a rebuild is advised when the setters changed (#3028 addendum A.5)")]
  static partial void LogHandlerChanged(ILogger logger, string entryKey, string applies);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "The collective defaults (Whizbang:Collectives coverage) changed since the last start; {Applies} recorded applies keep the options they recorded, and applies from now on take the new ones. A recapture re-decides recorded applies (#3028 addendum A.5)")]
  static partial void LogDefaultsChanged(ILogger logger, string applies);
}
