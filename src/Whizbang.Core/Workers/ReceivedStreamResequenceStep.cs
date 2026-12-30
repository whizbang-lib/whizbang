// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// The maintenance step that runs the received-stream re-sequence (#1629) on a schedule (#1627). In the normal flow a
/// late event of a received stream is stored after the events that arrived before it, and the read model is rewound so
/// a replay folds the origin's order; this step then stores the stream in that order, so a read by version agrees with
/// the replay.
/// </summary>
/// <remarks>
/// <para>
/// Each maintenance cycle examines up to <see cref="ReceivedStreamResequenceOptions.MaxStreamsPerCycle"/> streams,
/// resuming where the previous cycle stopped. Once a lap has walked the whole store, the next lap waits
/// <see cref="ReceivedStreamResequenceOptions.Interval"/>. The re-sequence itself is safe on a live system: it never
/// waits for a stream's lock and leaves a stream being written for a later lap.
/// </para>
/// <para>
/// It is registered as a singleton step, so the lap's position and the time the next lap is due live as long as the
/// host. It runs only when a driver registers an <see cref="IReceivedStreamResequencer"/>; off with
/// <see cref="ReceivedStreamResequenceOptions.Enabled"/> set to <see langword="false"/>.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs</tests>
/// <param name="logger">Logs each run.</param>
public sealed partial class ReceivedStreamResequenceStep(ILogger logger) : IMaintenanceStep {
  /// <summary>Who the scheduled run is recorded as having been requested by.</summary>
  public const string REQUESTED_BY = "maintenance";

  private const string REASON =
    "Scheduled re-sequence of received streams stored out of their origins' order (#1627)";

  private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private Guid? _resumeAfter;
  private DateTimeOffset? _nextLapAt;

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static ReceivedStreamResequenceStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new ReceivedStreamResequenceStep(services.GetService<ILogger<ReceivedStreamResequenceStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "received-stream-resequence";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await ResequenceAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one cycle when one is due, and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services: the options, the clock and the re-sequence.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The run's report, or null when the step is off, has no re-sequence to run, or the next lap is not due.</returns>
  public async Task<ReceivedStreamResequenceReport?> ResequenceAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var options = services.GetService<IOptions<ReceivedStreamResequenceOptions>>()?.Value ?? new ReceivedStreamResequenceOptions();
    if (!options.Enabled || services.GetService<IReceivedStreamResequencer>() is not { } resequencer) {
      return null;
    }
    var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    if (_nextLapAt is { } due && now < due) {
      return null;
    }
    var dryRun = options.Mode == ReceivedStreamResequenceMode.DryRun;
    var report = await resequencer.ResequenceAsync(new ReceivedStreamResequenceRequest {
      RequestedBy = REQUESTED_BY,
      Reason = REASON,
      BatchSize = options.BatchSize,
      MaxStreams = options.MaxStreamsPerCycle,
      StartAfterStreamId = _resumeAfter,
      // #2994: a dry run only counts; a declaring pass stops at its cap on rewinds and resumes there.
      DryRun = dryRun,
      MaxRewinds = dryRun ? null : options.MaxRewindsPerPass,
      // #3133: a stream that keeps coming back with no new received event is held; a dry run reports the holds it would make.
      MaxRepeatsWithoutNewEvents = options.MaxRepeatsWithoutNewEvents,
    }, cancellationToken).ConfigureAwait(false);
    _count(services.GetService<Whizbang.Core.Observability.PerspectiveMetrics>(), report);
    _resumeAfter = report.ResumeAfterStreamId;
    _nextLapAt = _resumeAfter is null ? now + options.Interval : null;
    _log(report, options.MaxRewindsPerPass);
    _logByPerspective(report);
    _warnOfRepeats(report, options.MaxRepeatsWithoutNewEvents);
    return report;
  }

  // #2994: what the pass found and declared, by mode. #3133: the streams that came back with no new received event, and
  // the streams held for it.
  private static void _count(Whizbang.Core.Observability.PerspectiveMetrics? metrics, ReceivedStreamResequenceReport report) {
    if (metrics is null) {
      return;
    }
    var mode = new KeyValuePair<string, object?>("mode", report.DryRun ? "dry_run" : "declare");
    var repeats = report.Resequenced.Count(s => s.Repeats > 0);
    if (repeats > 0) {
      metrics.ReceivedStreamResequenceRepeats.Add(repeats, mode);
    }
    var held = report.Skipped.Count(s => s.Reason == ResequenceSkipReason.Held);
    if (held > 0) {
      metrics.ReceivedStreamResequenceHeld.Add(held, mode);
    }
    if (report.Resequenced.Count == 0) {
      return;
    }
    metrics.ReceivedStreamResequenceOutOfOrder.Add(report.Resequenced.Count, mode);
    if (report.DryRun) {
      return;
    }
    // #3256: per perspective, from the perspectives each stream's re-sequence flagged; a re-sequence that does not name
    // them is counted untagged.
    foreach (var (perspective, rewinds) in _rewindsByPerspective(report)) {
      if (perspective is null) {
        metrics.ReceivedStreamResequenceDeclared.Add(rewinds);
      } else {
        metrics.ReceivedStreamResequenceDeclared.Add(rewinds, new KeyValuePair<string, object?>("perspective_name", perspective));
      }
    }
  }

  // #3256: the rewinds a pass declared, by the perspective whose cursor each flagged, in name order; null collects those of
  // a re-sequence that does not name its perspectives.
  private static List<(string? Perspective, int Rewinds)> _rewindsByPerspective(ReceivedStreamResequenceReport report) {
    var named = report.Resequenced.SelectMany(s => s.RewoundPerspectives)
      .GroupBy(p => p, StringComparer.Ordinal)
      .OrderBy(g => g.Key, StringComparer.Ordinal)
      .Select(g => ((string?)g.Key, g.Count()))
      .ToList();
    var unnamed = report.Resequenced.Where(s => s.RewoundPerspectives.Count == 0).Sum(s => s.PerspectivesRewound);
    if (unnamed > 0) {
      named.Add((null, unnamed));
    }
    return named;
  }

  // #3133: each stream named once: the first time it repeats, and the first pass that holds it. A dry run records nothing,
  // so it would name the same streams on every pass: it only counts them.
  private void _warnOfRepeats(ReceivedStreamResequenceReport report, int maxRepeats) {
    if (report.DryRun) {
      return;
    }
    foreach (var stream in report.Resequenced.Where(s => s.Repeats == 1)) {
      LogRepeated(_logger, stream.StreamId, stream.Moves.Count, stream.PerspectivesRewound, maxRepeats);
    }
    foreach (var stream in report.Skipped.Where(s => s.Reason == ResequenceSkipReason.Held && s.NewlyHeld)) {
      LogHeld(_logger, stream.StreamId, maxRepeats);
    }
  }

  private void _log(ReceivedStreamResequenceReport report, int maxRewindsPerPass) {
    var mode = report.DryRun ? "DryRun" : "Declare";
    // #2994: one line for a pass that found streams out of order, or stopped at its cap on rewinds.
    if (report.RewindCapReached) {
      LogPassAtTheCap(_logger, mode, report.Resequenced.Count, report.Rewinds, maxRewindsPerPass);
    } else if (report.Resequenced.Count > 0) {
      LogPass(_logger, mode, report.Resequenced.Count, report.Rewinds);
    }
    // A run that changed or left something is Information; a quiet one is Debug.
#pragma warning disable CA1873 // guarded by the IsEnabled checks, which the rule does not see through
    if (report.Resequenced.Count > 0 || report.Skipped.Count > 0) {
      if (_logger.IsEnabled(LogLevel.Information)) {
        LogRan(_logger, report.Format());
      }
    } else if (_logger.IsEnabled(LogLevel.Debug)) {
      LogQuiet(_logger, report.Format());
    }
#pragma warning restore CA1873
  }

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Received stream re-sequence ({Mode}): {Streams} stream(s) out of their origins' order, {Rewinds} perspective "
      + "rewind(s), under the cap. A dry run stores and declares nothing: set Whizbang:ReceivedStreamResequence:Mode to "
      + "Declare (the default) to store them and rewind their perspectives (#2994)")]
  static partial void LogPass(ILogger logger, string mode, int streams, int rewinds);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Received stream re-sequence ({Mode}): {Streams} stream(s) out of their origins' order, {Rewinds} perspective "
      + "rewind(s); stopped at the cap of {MaxRewindsPerPass} rewind(s) a pass (Whizbang:ReceivedStreamResequence:"
      + "MaxRewindsPerPass) and resumes there on the next pass (#2994)")]
  static partial void LogPassAtTheCap(ILogger logger, string mode, int streams, int rewinds, int maxRewindsPerPass);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Received stream {StreamId} was re-sequenced again with no new received events since its previous re-sequence "
      + "({Moved} event(s) moved, {Rewinds} perspective rewind(s)): a re-sequenced stream settles, so this one may never. It "
      + "is held once it comes back more than Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents ({MaxRepeats}) "
      + "time(s) in a row (#3133)")]
  static partial void LogRepeated(ILogger logger, Guid streamId, int moved, int rewinds, int maxRepeats);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Received stream {StreamId} held: it came back with no new received events after "
      + "Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents ({MaxRepeats}) re-sequence(s) in a row, so it is left "
      + "in its stored order and not rewound again until a new received event reaches it (#3133)")]
  static partial void LogHeld(ILogger logger, Guid streamId, int maxRepeats);

  // #3256: one line naming the perspectives a declaring pass rewound, and how many rewinds each.
  private void _logByPerspective(ReceivedStreamResequenceReport report) {
    if (report.DryRun || report.Rewinds == 0 || !_logger.IsEnabled(LogLevel.Information)) {
      return;
    }
    var parts = _rewindsByPerspective(report).Select(p => $"{p.Perspective ?? "unnamed"} {p.Rewinds}");
#pragma warning disable CA1873 // guarded by the IsEnabled check above, which the rule does not see through
    LogDeclaredByPerspective(_logger, report.Rewinds, string.Join(", ", parts));
#pragma warning restore CA1873
  }

  [LoggerMessage(EventId = 7, Level = LogLevel.Information,
    Message = "Received stream re-sequence declared {Rewinds} perspective rewind(s) this pass, by perspective: {ByPerspective} (#3256)")]
  static partial void LogDeclaredByPerspective(ILogger logger, int rewinds, string byPerspective);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "{Report}")]
  static partial void LogRan(ILogger logger, string report);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Report}")]
  static partial void LogQuiet(ILogger logger, string report);
}
