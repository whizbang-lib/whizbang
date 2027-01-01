// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// The maintenance step that carries rewind flags no queued work carries (#2811). A rewind runs from a drain pair, and a
/// pair forms only from a queued perspective row, so a cursor flagged RewindRequired while nothing is queued for its stream
/// (an operator's or a maintenance declaration, or a flag left after its row was dead-lettered) was never rewound. Each
/// pass asks the coordinator (<see cref="IWorkCoordinator.CarryFlaggedRewindsAsync"/>) to queue the trigger of at most
/// <see cref="PerspectiveRewindOptions.MaxFlaggedRewindsCarriedPerPass"/> such cursors, not carried within
/// <see cref="PerspectiveRewindOptions.FlaggedRewindCarryRetryInterval"/>.
/// </summary>
/// <remarks>
/// <para>
/// It runs in the maintenance cycle, so it is housekeeping-gated (never during a bulk load the gate defers for) and runs
/// on the maintainer turn. The flags found when the worker starts are carried by its startup scan, so a Blocking barrier
/// does not wait on them for a maintenance interval. The carry takes the cursors FOR UPDATE SKIP LOCKED and the queued row
/// is claimed under the claim's partition ownership, so one instance rewinds a pair however many run the step.
/// </para>
/// <para>
/// <see cref="PerspectiveRewindOptions.Enabled"/> set to <see langword="false"/> carries nothing, as it rewinds nothing.
/// </para>
/// </remarks>
/// <param name="logger">Logs what each pass carried and cleared.</param>
/// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FlaggedRewindCarryStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.FlaggedWithNoQueuedWork.cs:AFlagRaisedOnASettledStream_IsCarriedByTheMaintenancePass_AndTheStreamIsRewoundAsync</tests>
public sealed partial class FlaggedRewindCarryStep(ILogger<FlaggedRewindCarryStep> logger) : IMaintenanceStep {
  private const string MAINTENANCE_PASS = "maintenance pass";

  private readonly ILogger _logger = ArgumentGuard.NotNull(logger);

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FlaggedRewindCarryStepTests.cs:Step_IsNamed_AndChecksItsArgumentsAsync</tests>
  public static FlaggedRewindCarryStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new FlaggedRewindCarryStep(
      services.GetService<ILogger<FlaggedRewindCarryStep>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<FlaggedRewindCarryStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "flagged-rewind-carry";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    await CarryAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one pass and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services: <see cref="IWorkCoordinator"/>, the
  /// <see cref="PerspectiveRewindOptions"/> and, when the host has them, the <see cref="PerspectiveMetrics"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the pass carried and cleared; nothing when rewinds are off, the bound is zero or there is no
  /// coordinator.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FlaggedRewindCarryStepTests.cs:Carry_AsksTheCoordinatorWithTheConfiguredBoundAndRetry_AndCountsAndLogsWhatItCarriedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/FlaggedRewindCarryStepTests.cs:Carry_IsSkipped_WhenRewindsAreOff_TheBoundIsZero_OrThereIsNoCoordinatorAsync</tests>
  public async Task<FlaggedRewindCarry> CarryAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var options = services.GetService<IOptions<PerspectiveRewindOptions>>()?.Value ?? new PerspectiveRewindOptions();
    if (!options.Enabled || options.MaxFlaggedRewindsCarriedPerPass <= 0
        || services.GetService<IWorkCoordinator>() is not { } coordinator) {
      return default;
    }
    var carry = await coordinator.CarryFlaggedRewindsAsync(
      options.MaxFlaggedRewindsCarriedPerPass, options.FlaggedRewindCarryRetryInterval, cancellationToken).ConfigureAwait(false);
    Report(_logger, services.GetService<PerspectiveMetrics>(), carry, MAINTENANCE_PASS);
    return carry;
  }

  /// <summary>
  /// Counts and logs one carry: what was carried at Information, what was cleared at Warning (a rewind that will never
  /// happen). Shared by this step and the worker's startup scan.
  /// </summary>
  /// <param name="logger">Where the lines go.</param>
  /// <param name="metrics">The perspective metrics, when the host has them.</param>
  /// <param name="carry">What the carry did.</param>
  /// <param name="source">What ran it, for the log line.</param>
  internal static void Report(ILogger logger, PerspectiveMetrics? metrics, FlaggedRewindCarry carry, string source) {
    if (carry.Carried > 0) {
      metrics?.FlaggedRewindsCarried.Add(carry.Carried);
      LogCarried(logger, carry.Carried, source);
    }
    if (carry.Cleared > 0) {
      metrics?.FlaggedRewindsCleared.Add(carry.Cleared);
      LogCleared(logger, carry.Cleared, source);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Rewind flags with no queued work: carried {Carried} ({Source}); each trigger is queued, so its stream is rewound (#2811)")]
  private static partial void LogCarried(ILogger logger, int carried, string source);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Rewind flags with no queued work: cleared {Cleared} ({Source}) whose rewind can never replay anything: no event at or "
            + "after the trigger still has a body, so the read model keeps what it holds (#2811)")]
  private static partial void LogCleared(ILogger logger, int cleared, string source);
}
