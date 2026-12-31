// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Health;

/// <summary>
/// Reports <see cref="ComponentState.Degraded"/> (never <see cref="ComponentState.Faulted"/>) while an index a table
/// rewrite damaged is not repaired (#3442): lookups by its full key can miss rows.
/// </summary>
/// <remarks>
/// Reads the reading the damaged-index gauges report (<see cref="MaintenanceMetrics.UpdateDamagedIndexes"/>), which the
/// maintainer duty's holder takes each cycle; any other instance reports operational. An index only suspected, and
/// rebuilt as a precaution, is not reported.
/// </remarks>
/// <param name="metrics">The maintenance metrics holding the latest reading.</param>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs:WhatIsLeft_IsMeasuredByIndexAndTable_UntilTheReadingIsWithdrawnAsync</tests>
public sealed class DamagedIndexHealthSource(MaintenanceMetrics metrics) : IWhizbangHealthSource {
  private readonly MaintenanceMetrics _metrics = ArgumentGuard.NotNull(metrics);

  /// <inheritdoc />
  public string Component => "index-integrity";

  /// <summary>Degraded: the service serves, but a lookup through the damaged index can miss a row; never Faulted.</summary>
  public ComponentState WorstState => ComponentState.Degraded;

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var damaged = _metrics.CurrentDamagedIndexes.Where(static d => d.Proven).ToList();
    return ValueTask.FromResult(damaged.Count == 0
      ? new ComponentHealth(ComponentState.Operational)
      : new ComponentHealth(ComponentState.Degraded, "damaged index(es): " + string.Join("; ", damaged.Select(static d => string.Create(
          CultureInfo.InvariantCulture,
          $"{d.IndexName} on {d.TableName} ({d.BlankEntries ?? 0} blank entries, {d.DuplicateKeys} keys held by two or more rows)")))
        + ". Lookups by the full key can miss rows until the maintenance cycle repairs them (#3442)"));
  }
}
