// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that writes each superseding event type's resolved layout (<see cref="SupersedeLayouts"/>, #2435)
/// where the superseded-event reaper reads it (<c>wh_supersede_layouts</c>), so the reaper turns an older copy into a
/// marker, removes it or keeps it whole as this service's declarations and configuration say.
/// </summary>
/// <remarks>
/// <para>
/// One statement a cycle (<c>wh_set_supersede_layouts</c>), which writes only the rows that differ: a cycle that finds the
/// table as the service resolved it writes nothing. A type is written under its current stored name and under each of its
/// former names from the pinned-type ledger, since an older copy is treated by the layout of the name it is stored under.
/// </para>
/// <para>
/// The reaper runs in the built-in housekeeping, before the steps of the same cycle, so a layout reaches it one cycle
/// after the service starts or its configuration changes. Until then a type has no row, or its earlier one: with no row
/// its older copies are kept whole, so nothing is ever converted or removed by a layout the service did not resolve.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedeLayoutStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersedingKeyTests.cs:TheRegisteredLayoutStep_WritesTheResolvedLayout_AndTheReaperKeepsTheEnvelopeAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class SupersedeLayoutStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs a cycle that changed the stored layouts.</param>
  public SupersedeLayoutStep(ILogger<SupersedeLayoutStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static SupersedeLayoutStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new SupersedeLayoutStep(services.GetService<ILogger<SupersedeLayoutStep>>() ?? NullLogger<SupersedeLayoutStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "supersede-layouts";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    await SyncAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Writes the resolved layouts and says how many stored rows it changed.</summary>
  /// <param name="services">The cycle's services: the resolved <see cref="SupersedeLayouts"/> (resolved from
  /// <see cref="SupersedingLayoutOptions"/> when the host registered none), the message-type catalog for former names, and
  /// the database through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The rows written or removed; 0 when the table already held the resolved layouts.</returns>
  public async Task<int> SyncAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var layouts = services.GetService<SupersedeLayouts>()
      ?? SupersedeLayouts.Resolve(services.GetService<IOptions<SupersedingLayoutOptions>>()?.Value ?? new SupersedingLayoutOptions());
    var (names, numbers) = StoredLayouts(layouts, services.GetService<IMessageTypeCatalog>());
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_set_supersede_layouts($1, $2)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = names });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Smallint, Value = numbers });
    var changed = (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (changed > 0) {
      LogChanged(_logger, changed, names.Length);
    }
    return changed;
  }

  /// <summary>
  /// Each stored name of each superseding type with its layout's number: the type's current stored name, and each former
  /// name from the pinned-type ledger in its stored form. A name two types claim keeps the first, in the resolved order.
  /// </summary>
  /// <param name="layouts">The resolved layouts.</param>
  /// <param name="catalog">This service's message types, for former names; null for none.</param>
  /// <returns>The names and, at the same positions, the layouts.</returns>
  internal static (string[] Names, short[] Layouts) StoredLayouts(SupersedeLayouts layouts, IMessageTypeCatalog? catalog) {
    var formerNames = (catalog?.GetAll() ?? [])
      .GroupBy(e => e.Type).ToDictionary(g => g.Key, g => g.SelectMany(e => e.FormerNames).ToList());
    var byName = new Dictionary<string, short>(StringComparer.Ordinal);
    foreach (var type in layouts.Types) {
      byName.TryAdd(TypeNameFormatter.Format(type.EventType), (short)type.Layout);
      foreach (var former in formerNames.GetValueOrDefault(type.EventType, [])) {
        byName.TryAdd(TypeNameFormatter.FormatFormerName(type.EventType, former), (short)type.Layout);
      }
    }
    return ([.. byName.Keys], [.. byName.Values]);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Superseding layouts: {Changed} stored layout rows written or removed; {Names} stored type names now have the layout this service resolved")]
  private static partial void LogChanged(ILogger logger, int changed, int names);
}
