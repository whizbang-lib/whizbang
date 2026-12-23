// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Commands.System;
using Whizbang.Core.RunControl;
using Whizbang.Core.Security;
using Whizbang.Core.Workers;

namespace Whizbang.Core.RunRequests;

/// <summary>
/// Records a run request on the instance that receives its command (#3290): checks it, refuses what this service will not
/// run (with the reason on the request's row), records the rest for the duty holder, and wakes the local maintenance
/// worker so a request this instance can run starts on its next request tick.
/// </summary>
/// <remarks>
/// <para>
/// A request is refused, and recorded refused, when: run requests are disabled; processing is paused, the instance stands
/// down or it is stopping; it names a kind nothing registers, more names than <see cref="RunRequestOptions.MaxTargets"/>,
/// no name for a kind that needs one, or a name its kind does not register (each unknown name is listed); it limits a
/// check to an origin service the check cannot be limited to; or the authorizer rejects it.
/// </para>
/// <para>
/// The request is keyed by the command's request id, or its message id: a redelivered command finds its request already
/// recorded and records nothing new. A request for work already pending or running coalesces with it.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestIntakeTests.cs</tests>
internal sealed partial class RunRequestIntake(IServiceProvider services, ILogger<RunRequestIntake>? logger = null) {
  private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));
  private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

  /// <summary>Records the request <paramref name="command"/> carries.</summary>
  /// <param name="command">The command.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stored request, or null where no run request store is registered.</returns>
  public Task<RunRequestSubmitted?> SubmitAsync(IRunNowCommand command, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(command);
    var requestId = command.RequestId
      ?? (MessageContextAccessor.CurrentContext is { } context ? context.MessageId.Value : (Guid)ValueObjects.TrackedGuid.New());
    return SubmitAsync(command.ToSubmission(requestId), cancellationToken);
  }

  /// <summary>Checks and records <paramref name="submission"/>.</summary>
  /// <param name="submission">The request.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stored request, or null where no run request store is registered.</returns>
  public async Task<RunRequestSubmitted?> SubmitAsync(RunRequestSubmission submission, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(submission);
    using var scope = _services.CreateScope();
    var sp = scope.ServiceProvider;
    if (sp.GetService<IRunRequestStore>() is not { } store) {
      LogNoStore(_logger, submission.RequestId, submission.Kind);
      return null;
    }
    var options = sp.GetRequiredService<IOptions<RunRequestOptions>>().Value;
    var normalized = _normalize(sp, submission, options, out var refusal);
    if (refusal is null) {
      var authorization = await sp.GetRequiredService<IRunRequestAuthorizer>()
        .AuthorizeAsync(normalized, cancellationToken).ConfigureAwait(false);
      if (!authorization.Allowed) {
        refusal = $"refused by the run request authorizer: {authorization.Reason}";
      }
    }
    normalized = normalized with {
      RefusedBecause = refusal,
      WaitsForIdleGate = refusal is null && string.Equals(normalized.Kind, RunRequestKinds.MAINTENANCE, StringComparison.Ordinal)
        && !normalized.SkipIdleGate,
    };
    var clock = sp.GetService<TimeProvider>() ?? TimeProvider.System;
    var submitted = await store.SubmitAsync(normalized, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    if (!submitted.Recorded) {
      LogRedelivered(_logger, submitted.Request.RequestId, submitted.Request.Status);
      return submitted;
    }
    var stored = submitted.Request;
    if (stored.Status == RunRequestStatus.Refused) {
      LogRefused(_logger, stored.RequestId, stored.Kind, stored.Error);
      if (stored.ReportBack) {
        await RunRequestExecutor.ReportAsync(sp, stored, _logger).ConfigureAwait(false);
      }
      return submitted;
    }
    if (stored.CoalescedInto is { } primary) {
      LogCoalesced(_logger, stored.RequestId, primary);
    } else {
      LogRecorded(_logger, stored.RequestId, stored.Kind, stored.Targets, stored.WaitsForIdleGate);
    }
    // The doorbell wakes every instance; waking this one directly covers a host whose signal bus does not reach itself.
    sp.GetService<MaintenanceWorker>()?.RequestImmediateTick();
    return submitted;
  }

  /// <summary>
  /// The submission with its names trimmed, de-duplicated, spelled as registered and sorted, and the first reason this
  /// service refuses it, or null.
  /// </summary>
  private static RunRequestSubmission _normalize(IServiceProvider sp, RunRequestSubmission submission, RunRequestOptions options,
      out string? refusal) {
    var requested = submission.Targets.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
      .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    refusal = _haltedReason(sp, options);
    if (refusal is not null) {
      return submission with { Targets = _sorted(requested) };
    }
    if (requested.Count > Math.Max(1, options.MaxTargets)) {
      refusal = $"it names {requested.Count} tasks, more than {RunRequestOptions.SECTION}:{nameof(RunRequestOptions.MaxTargets)} ({options.MaxTargets})";
      return submission with { Targets = _sorted(requested) };
    }
    var known = KnownNames(sp, submission.Kind);
    if (known is null) {
      refusal = $"no run request kind '{submission.Kind}' is registered in this service";
      return submission with { Targets = _sorted(requested) };
    }
    if (requested.Count == 0 && !string.Equals(submission.Kind, RunRequestKinds.MAINTENANCE, StringComparison.Ordinal)) {
      refusal = $"a {submission.Kind} request names what to run; registered: {string.Join(", ", known)}";
      return submission with { Targets = [] };
    }
    var spelled = new List<string>(requested.Count);
    var unknown = new List<string>();
    foreach (var name in requested) {
      var match = known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
      if (match is null) {
        unknown.Add(name);
      } else {
        spelled.Add(match);
      }
    }
    if (unknown.Count > 0) {
      refusal = $"unknown {submission.Kind} name(s): {string.Join(", ", unknown)}; registered: {string.Join(", ", known)}";
      return submission with { Targets = _sorted(requested) };
    }
    var targets = _sorted(spelled);
    if (submission.OriginServiceId is not null) {
      var limited = _originRefusal(sp, submission.Kind, targets);
      if (limited is not null) {
        refusal = limited;
      }
    }
    return submission with { Targets = targets };
  }

  /// <summary>
  /// The names a request of <paramref name="kind"/> may name in this service, or null when nothing registers the kind:
  /// for maintenance, the cycle's tasks (<see cref="MaintenanceWorker.TaskNames"/>) and each registered step's name; for
  /// any other kind, the registered actions of that kind.
  /// </summary>
  /// <param name="services">The services the steps and actions are resolved from.</param>
  /// <param name="kind">The kind.</param>
  /// <returns>The names, or null.</returns>
  internal static IReadOnlyList<string>? KnownNames(IServiceProvider services, string kind) {
    if (string.Equals(kind, RunRequestKinds.MAINTENANCE, StringComparison.Ordinal)) {
      return [.. MaintenanceWorker.TaskNames, .. services.GetServices<IMaintenanceStep>().Select(s => s.Name)];
    }
    var names = services.GetServices<IRunNowAction>().Where(a => string.Equals(a.Kind, kind, StringComparison.Ordinal))
      .Select(a => a.Name).ToList();
    return names.Count == 0 ? null : names;
  }

  private static string? _originRefusal(IServiceProvider sp, string kind, IReadOnlyList<string> targets) {
    if (string.Equals(kind, RunRequestKinds.MAINTENANCE, StringComparison.Ordinal)) {
      return "a maintenance request cannot be limited to an origin service";
    }
    var actions = sp.GetServices<IRunNowAction>().Where(a => string.Equals(a.Kind, kind, StringComparison.Ordinal)).ToList();
    var unlimited = targets.Where(t => !actions.Exists(a => a.AcceptsOrigin && string.Equals(a.Name, t, StringComparison.Ordinal))).ToList();
    return unlimited.Count == 0 ? null : $"cannot be limited to an origin service: {string.Join(", ", unlimited)}";
  }

  private static string? _haltedReason(IServiceProvider sp, RunRequestOptions options) {
    if (!options.Enabled) {
      return $"run requests are disabled in this service ({RunRequestOptions.SECTION}:{nameof(RunRequestOptions.Enabled)})";
    }
    if (sp.GetService<IWhizbangRunController>() is { HaltedFor: { } reason }) {
      return reason switch {
        RunHaltReason.Pause => "processing is paused on this instance",
        RunHaltReason.StandDown => "this instance stands down for a newer version",
        _ => "this instance is stopping",
      };
    }
    return sp.GetService<WhizbangRunPermit>() is { IsRunning: false } ? "processing is paused on this instance" : null;
  }

  private static List<string> _sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Run request {RequestId} ({Kind}) was not recorded: no run request store is registered in this host (#3290)")]
  static partial void LogNoStore(ILogger logger, Guid requestId, string kind);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Run request {RequestId} ({Kind}) refused: {Reason} (#3290)")]
  static partial void LogRefused(ILogger logger, Guid requestId, string kind, string? reason);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Run request {RequestId} recorded: {Kind} [{Targets}], waits for the idle gate: {WaitsForIdleGate} (#3290)")]
  static partial void LogRecorded(ILogger logger, Guid requestId, string kind, IReadOnlyList<string> targets, bool waitsForIdleGate);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Run request {RequestId} coalesced with open request {Primary}, which runs the same work (#3290)")]
  static partial void LogCoalesced(ILogger logger, Guid requestId, Guid primary);

  [LoggerMessage(EventId = 5, Level = LogLevel.Debug,
    Message = "Run request {RequestId} was already recorded ({Status}): a redelivered command records nothing new (#3290)")]
  static partial void LogRedelivered(ILogger logger, Guid requestId, RunRequestStatus status);
}
