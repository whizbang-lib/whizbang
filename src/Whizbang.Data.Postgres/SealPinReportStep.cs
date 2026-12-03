// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// An origin whose seal cannot advance because repair gave up on a discrepancy at or above it (#2667): the lowest such
/// discrepancy, how many there are, and how many streams the origin's seal holds from archiving.
/// </summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="OriginServiceName">The origin's name, from its last checkpoint (its id when none was recorded).</param>
/// <param name="SealedThrough">Where the seal stands: positions below it are verified.</param>
/// <param name="TenantScope">The lowest discrepancy's tenant ('' when none).</param>
/// <param name="EventType">The lowest discrepancy's event type.</param>
/// <param name="WindowFrom">The exclusive floor of the positions it was found in; null when compared over the whole history.</param>
/// <param name="WindowUntil">The inclusive ceiling of those positions; null when compared over the whole history.</param>
/// <param name="State"><c>unhealable</c> (repair cannot change it) or <c>exhausted</c> (repair spent its budget).</param>
/// <param name="PinningBuckets">How many discrepancies repair gave up on at or above the seal.</param>
/// <param name="HeldStreams">The streams this origin's seal holds from a cut, counted up to a cap.</param>
/// <param name="HeldCapped">Whether that count stopped at the cap.</param>
/// <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Pins_NameTheLowestDiscrepancyRepairGaveUpOn_AtOrAboveTheSeal_OfEachAuditedOriginAsync</tests>
public sealed record SealPin(
  Guid OriginServiceId, string OriginServiceName, long SealedThrough, string TenantScope, string EventType, long? WindowFrom,
  long? WindowUntil, string State, long PinningBuckets, long HeldStreams, bool HeldCapped);

/// <summary>
/// The origins <see cref="SealPinReportStep"/> has warned about (#2667). A singleton, so each pinned origin is warned
/// about once and not again on later maintenance cycles while its pin stands; an origin whose pin clears is forgotten, so
/// a pin that returns is warned about again. Held in process: a restart, or another instance taking the maintainer
/// duty, warns once more.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Step_WarnsOncePerPinnedOrigin_NotPerStreamOrRun_AndAgainOnlyOnceThePinClearedAndReturnedAsync</tests>
public sealed class SealPinMemory {
  private readonly ConcurrentDictionary<Guid, byte> _warned = new();

  // True the first time the origin is seen pinned since it was last forgotten.
  internal bool FirstSighting(Guid originServiceId) => _warned.TryAdd(originServiceId, 0);

  // Forgets every origin no longer pinned.
  internal void KeepOnly(IReadOnlyCollection<Guid> pinned) {
    foreach (var origin in _warned.Keys.Where(o => !pinned.Contains(o))) {
      _ = _warned.TryRemove(origin, out _);
    }
  }
}

/// <summary>
/// The maintenance step that names every origin whose seal is pinned by a discrepancy repair gave up on (#2667). An
/// origin's seal advances only over a window that starts at it and matches; an exhausted or unhealable ledger row at or
/// above the seal never will, so the seal advances up to it and never past it (#2668), and the "cut waits for seal" gate
/// holds every stream holding that origin's events at or above the seal from archiving until it is repaired or excluded. The step logs one Warning per pinned origin, naming the origin, the lowest such discrepancy's tenant, type
/// and positions, and how many streams the seal holds; it does not repeat it per stream or per run.
/// </summary>
/// <remarks>
/// It reads <c>wh_integrity_seal_pins(p_max_attempts)</c> (migration 796), one row per pinned origin, each maintenance
/// cycle; the repair budget is <see cref="StreamIntegrityOptions.MaxRepairAttemptsPerBucket"/>. The seal never advances
/// past such a discrepancy on its own (#2668, resilience/stream-integrity#a-seal-advances-below-a-gap); this step makes
/// the pin visible.
/// </remarks>
/// <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is bound.")]
public sealed partial class SealPinReportStep : IMaintenanceStep {
  private readonly ILogger _logger;
  private readonly SealPinMemory _memory;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each newly pinned origin at Warning.</param>
  /// <param name="memory">The origins already warned about, shared across cycles.</param>
  public SealPinReportStep(ILogger logger, SealPinMemory memory) {
    ArgumentNullException.ThrowIfNull(logger);
    ArgumentNullException.ThrowIfNull(memory);
    _logger = logger;
    _memory = memory;
  }

  /// <summary>Builds the step from a host's services: the host's logger when it has one, and its <see cref="SealPinMemory"/>.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinReportSqlTests.cs:Step_WithNoIntegrityOptions_CountsTheDefaultRepairBudget_AndFromServicesUsesTheHostsMemoryAsync</tests>
  public static SealPinReportStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new SealPinReportStep(
      services.GetService<ILogger<SealPinReportStep>>() ?? (ILogger)NullLogger.Instance,
      services.GetRequiredService<SealPinMemory>());
  }

  /// <inheritdoc />
  public string Name => "seal-pin-report";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await ReportAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Reads the pinned origins and warns about each one not warned about since its pin last cleared.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>Every pinned origin, warned about now or before.</returns>
  public async Task<IReadOnlyList<SealPin>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = services.GetRequiredService<PostgresArchiveConnection>();
    var maxAttempts = (services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions()).MaxRepairAttemptsPerBucket;
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var pins = new List<SealPin>();
    await using (var connection = await database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new NpgsqlCommand(
        "SELECT pin_origin_service_id, pin_origin_service_name, pin_sealed_through, pin_tenant_scope, pin_event_type, " +
        "pin_window_from, pin_window_until, pin_state, pinning_buckets, held_streams, held_capped " +
        $"FROM {prefix}wh_integrity_seal_pins($1, $2)", connection);
      command.Parameters.AddWithValue(maxAttempts);
      command.Parameters.AddWithValue(HELD_COUNT_CAP);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        pins.Add(new SealPin(
          reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
          await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(5),
          await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(6),
          reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetBoolean(10)));
      }
    }
    _memory.KeepOnly(pins.ConvertAll(p => p.OriginServiceId));
    foreach (var pin in pins.Where(p => _memory.FirstSighting(p.OriginServiceId))) {
      LogPinned(_logger, pin.OriginServiceName, pin.OriginServiceId, pin.SealedThrough, pin.State, pin.TenantScope, pin.EventType,
        _positions(pin), pin.PinningBuckets, pin.HeldStreams, pin.HeldCapped);
    }
    return pins;
  }

  /// <summary>The most held streams one origin's count reads; at the cap it reads as at least that many.</summary>
  private const int HELD_COUNT_CAP = 100_000;

  // A ledger row's window is stamped whole or not at all (097): both bounds, or neither for a whole-history compare.
  private static string _positions(SealPin pin) =>
    pin.WindowFrom is null
      ? "the whole history"
      : string.Create(CultureInfo.InvariantCulture, $"positions after {pin.WindowFrom} through {pin.WindowUntil}");

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log message: each parameter is a structured field an operator filters on (origin, tenant, type, positions, counts), so a parameter object would hide them from the log.")]
  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Integrity seal vs origin {OriginServiceName} ({OriginServiceId}) cannot advance past {SealedThrough}: repair " +
              "gave up ({State}) on tenant '{TenantScope}', type {EventType}, {Positions}, one of {PinningBuckets} such " +
              "discrepancies at or above the seal. The cut-waits-for-seal gate holds {HeldStreams} streams (capped: {HeldCapped}) " +
              "holding this origin's events from archiving until the discrepancy is repaired or excluded. Logged once per " +
              "origin (#2667)")]
  static partial void LogPinned(ILogger logger, string originServiceName, Guid originServiceId, long sealedThrough, string state,
    string tenantScope, string eventType, string positions, long pinningBuckets, long heldStreams, bool heldCapped);
}
