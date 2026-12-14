// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>Decides recorded collective applies again (#3028 addendum A.6). Declared for the phase 6 tests; not built yet.</summary>
public sealed class CollectiveRecapture : ICollectiveRecapture {
  /// <summary>Creates the recapture.</summary>
  /// <param name="services">The scope's services.</param>
  /// <param name="database">The service's database.</param>
  /// <param name="entries">The host's collective apply handlers.</param>
  public CollectiveRecapture(IServiceProvider services, PostgresArchiveConnection database, IReadOnlyList<CollectiveApplyEntry> entries) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(entries);
  }

  /// <inheritdoc/>
  public Task<CollectiveRecaptureResult> RunAsync(
      Type modelType, IReadOnlyList<Guid>? applies, bool dryRun, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException("#3028 P6: recapture does not exist yet.");
}

/// <summary>A recapture pass as stored (#3028 addendum A.6).</summary>
/// <param name="PassId">The pass.</param>
/// <param name="Model">The model's CLR name.</param>
/// <param name="Perspectives">The perspectives whose rows are the model's records.</param>
/// <param name="Cursor">The last record the delta passed.</param>
/// <param name="DeltaDoneAt">When the delta passed the last record.</param>
/// <param name="FinishedAt">When the pass closed.</param>
/// <param name="Counts">The counts so far.</param>
public sealed record CollectiveRecapturePass(
  long PassId, string Model, IReadOnlyList<string> Perspectives, Guid? Cursor, DateTimeOffset? DeltaDoneAt, DateTimeOffset? FinishedAt,
  CollectiveRecaptureResult Counts);

/// <summary>The memory of compared applies (#3028 addendum A.5). Declared for the phase 6 tests; not built yet.</summary>
/// <param name="capacity">The most applies remembered.</param>
public sealed class CollectiveFingerprintChecks(int capacity) {
  /// <summary>Whether the apply is still to be compared.</summary>
  /// <param name="applyId">The apply.</param>
  /// <returns>Always true for now.</returns>
  public bool TryBegin(long applyId) => capacity >= 0 && applyId >= 0;
}

/// <summary>One change the drift report found (#3028 addendum A.5).</summary>
/// <param name="EntryKey">The handler's entry key, or empty for the defaults.</param>
/// <param name="Applies">The recorded applies counted.</param>
/// <param name="AtLeast">Whether the count reached the cap.</param>
public sealed record CollectiveDrift(string EntryKey, long Applies, bool AtLeast);

/// <summary>The startup drift report (#3028 addendum A.5). Declared for the phase 6 tests; not built yet.</summary>
/// <param name="logger">Where the report goes.</param>
public sealed class CollectiveDriftReportStep(Microsoft.Extensions.Logging.ILogger<CollectiveDriftReportStep> logger) : IMaintenanceStep {
  /// <summary>The entry key the defaults' fingerprint is stored under.</summary>
  public const string DEFAULTS_KEY = "";

  /// <summary>Creates the step from the scope's services.</summary>
  /// <param name="services">The scope.</param>
  /// <returns>The step.</returns>
  public static CollectiveDriftReportStep FromServices(IServiceProvider services) =>
    throw new NotImplementedException("#3028 P6: the drift report does not exist yet.");

  /// <inheritdoc/>
  public string Name => logger is null ? string.Empty : "collective-drift-report";

  /// <inheritdoc/>
  public Task RunAsync(MaintenanceRunContext context) => throw new NotImplementedException("#3028 P6: the drift report does not exist yet.");

  /// <summary>Compares, reports and stores.</summary>
  /// <param name="services">The scope.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each change found.</returns>
  public Task<IReadOnlyList<CollectiveDrift>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) =>
    throw new NotImplementedException($"#3028 P6: the drift report ({Name}) does not exist yet.");

  /// <summary>The fingerprint of the defaults' coverage.</summary>
  /// <param name="defaults">The defaults.</param>
  /// <returns>Nothing yet.</returns>
  public static string DefaultsFingerprint(CollectiveDefaults defaults) =>
    throw new NotImplementedException("#3028 P6: the drift report does not exist yet.");
}

/// <summary>Registers the recapture (#3028 addendum A.6). Declared for the phase 6 tests; registers nothing yet.</summary>
public static class CollectiveRecaptureServiceCollectionExtensions {
  /// <summary>Registers nothing yet.</summary>
  /// <param name="services">The host's services.</param>
  /// <param name="handPassed">A hand-passed handler table, or none.</param>
  /// <returns>The services.</returns>
  public static IServiceCollection AddCollectiveRecapture(this IServiceCollection services, IReadOnlyList<CollectiveApplyEntry>? handPassed = null) {
    ArgumentNullException.ThrowIfNull(services);
    GC.KeepAlive(handPassed);
    return services;
  }
}
