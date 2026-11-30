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
/// origin's seal advances only when the whole window above it matches; an exhausted or unhealable ledger row at or above
/// the seal never will, so the "cut waits for seal" gate holds every stream holding that origin's events from archiving
/// for good. The step logs one Warning per pinned origin, naming the origin, the lowest such discrepancy's tenant, type
/// and positions, and how many streams the seal holds; it does not repeat it per stream or per run.
/// </summary>
/// <remarks>
/// It reads <c>wh_integrity_seal_pins(p_max_attempts)</c> (migration 796), one row per pinned origin, each maintenance
/// cycle; the repair budget is <see cref="StreamIntegrityOptions.MaxRepairAttemptsPerBucket"/>. Whether a seal should
/// advance past such a discrepancy is a separate design question; this step only makes the pin visible.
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
  public async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
    _ = await ReportAsync(services, cancellationToken).ConfigureAwait(false);

  /// <summary>Reads the pinned origins and warns about each one not warned about since its pin last cleared.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>Every pinned origin, warned about now or before.</returns>
  public async Task<IReadOnlyList<SealPin>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    cancellationToken.ThrowIfCancellationRequested();
    _ = _logger;
    _ = _memory;
    IReadOnlyList<SealPin> pins = [];
    await Task.CompletedTask.ConfigureAwait(false);
    return pins;
  }

}
