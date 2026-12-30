// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Temporal;

/// <summary>
/// The temporal <see cref="IOccurrencePublishGate"/> — the thing that actually runs the developer's
/// <see cref="IScheduleFireHook"/> <em>immediately before a scheduled occurrence executes</em>.
/// <para>
/// It claims only messages whose metadata marks them as schedule occurrences (stamped by
/// <c>_wh_spawn_occurrence</c>); everything else proceeds untouched. With no hook registered it also
/// proceeds, so the gate is inert until a developer opts in.
/// </para>
/// <para>
/// Why here and not at spawn time: occurrence creation is an atomic SQL claim+advance (that is what makes
/// it exactly-once), so C# cannot run inside it. Gating <em>execution</em> instead preserves exactly-once
/// creation while still giving the developer the last word before the job runs.
/// </para>
/// </summary>
/// <docs>fundamentals/temporal/pre-fire-hook</docs>
/// <remarks>Constructor.</remarks>
public sealed partial class ScheduleOccurrencePublishGate(IServiceScopeFactory scopeFactory, ILogger<ScheduleOccurrencePublishGate> logger) : IOccurrencePublishGate {

  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly ILogger<ScheduleOccurrencePublishGate> _logger = ArgumentGuard.NotNull(logger);

  /// <inheritdoc />
  public async ValueTask<OccurrencePublishDecision> EvaluateAsync(
      OutboxWork work, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(work);

    // Cheap reject: not a schedule occurrence => nothing to gate.
    if (!TryReadOccurrence(work.MetadataJson, work.MessageId, work.MessageType, out var context)) {
      return OccurrencePublishDecision.Proceed;
    }

    using var scope = _scopeFactory.CreateScope();
    // #3406: the attempt at this occurrence begins here. The completion or failure flush reads the ledger to record, in
    // the statement that completes or fails the outbox row, what became of it. A host built by hand may register none.
    var ledger = scope.ServiceProvider.GetService<OccurrenceRunLedger>();
    ledger?.Begin(context.OccurrenceId);
    var hook = scope.ServiceProvider.GetService<IScheduleFireHook>();
    if (hook is null) {
      return OccurrencePublishDecision.Proceed;   // no hook registered => unchanged behaviour
    }

    FireDecision decision;
    try {
      decision = await hook.OnBeforeFireAsync(context, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      // A throwing hook must not silently drop the job: fail open (run it) and make the fault loud.
      LogHookFailed(_logger, context.ScheduleId, ex);
      return OccurrencePublishDecision.Proceed;
    }

    var store = scope.ServiceProvider.GetService<IScheduleOccurrenceStore>();

    switch (decision.Action) {
      case FireAction.Skip:
        await _recordDroppedAsync(ledger, store, context, ScheduleRunStatus.Skipped, "skipped by pre-fire hook", cancellationToken)
          .ConfigureAwait(false);
        LogSkipped(_logger, context.ScheduleId, context.OccurrenceId);
        return OccurrencePublishDecision.Drop;

      case FireAction.Cancel:
        var manager = scope.ServiceProvider.GetService<IScheduleManager>();
        if (manager is not null) {
          _ = await manager.CancelAsync(context.ScheduleId, expectedVersion: null, cancellationToken)
            .ConfigureAwait(false);
        }
        // #3410: this occurrence is recorded as canceled, as the undelivered ones the cancel above cascaded to are.
        await _recordDroppedAsync(ledger, store, context, ScheduleRunStatus.Canceled, "schedule canceled by pre-fire hook", cancellationToken)
          .ConfigureAwait(false);
        LogCanceled(_logger, context.ScheduleId, context.OccurrenceId);
        return OccurrencePublishDecision.Drop;

      case FireAction.Defer:
        if (store is null) {
          return OccurrencePublishDecision.Proceed;   // can't defer => run it rather than lose it
        }
        await store.DeferAsync(context.OccurrenceId, decision.DeferUntil!.Value, cancellationToken)
          .ConfigureAwait(false);
        // Nothing became of it yet: it stays fired, and its next attempt begins again.
        ledger?.Forget(context.OccurrenceId);
        LogDeferred(_logger, context.ScheduleId, context.OccurrenceId);
        return OccurrencePublishDecision.Deferred;

      default:
        // Proceed — optionally writing back a re-resolved authority snapshot for subsequent fires.
        if (decision.RefreshedAuthorityClaimsJson is { } refreshed && store is not null) {
          await store.RefreshAuthorityClaimsAsync(context.ScheduleId, refreshed, cancellationToken)
            .ConfigureAwait(false);
        }
        return OccurrencePublishDecision.Proceed;
    }
  }

  // What a hook decided for an occurrence it dropped (#3406). With the ledger, the completion of the dropped row records
  // it on the occurrence's run row, in that statement; without one (a host built by hand) the store writes it now.
  private static async ValueTask _recordDroppedAsync(
      OccurrenceRunLedger? ledger, IScheduleOccurrenceStore? store, ScheduleFireContext context, ScheduleRunStatus status, string note,
      CancellationToken cancellationToken) {
    if (ledger is not null) {
      ledger.Decide(context.OccurrenceId, status, note);
    } else if (store is not null) {
      await store.LogRunAsync(context.ScheduleId, context.OccurrenceId, (short)status, note, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Reads the occurrence context out of the raw outbox metadata. Returns false for any message that is
  /// not a schedule occurrence (no <c>scheduleId</c>), which is the overwhelmingly common case.
  /// </summary>
  internal static bool TryReadOccurrence(
      string? metadataJson, Guid messageId, string eventType, out ScheduleFireContext context) {
    context = default;
    if (string.IsNullOrWhiteSpace(metadataJson)) {
      return false;
    }

    try {
      using var doc = JsonDocument.Parse(metadataJson);
      var root = doc.RootElement;
      if (root.ValueKind != JsonValueKind.Object
          || !root.TryGetProperty("scheduleId", out var sid)
          || sid.ValueKind != JsonValueKind.String
          || !sid.TryGetGuid(out var scheduleId)) {
        return false;
      }

      var occurrenceNumber = root.TryGetProperty("occurrence", out var occ) && occ.TryGetInt64(out var n) ? n : 0L;
      // A schedule stored with no authority carries a JSON null here, which is no principal (and not a string to read).
      var authority = root.TryGetProperty("authorityPrincipalId", out var ap) && ap.ValueKind == JsonValueKind.String
        && ap.TryGetGuid(out var a)
        ? a : Guid.Empty;
      var claims = root.TryGetProperty("authorityClaims", out var ac) && ac.ValueKind is not JsonValueKind.Null
        ? ac.GetRawText() : null;

      // #3412: an occurrence of a schedule that runs as the system says so, and names no principal.
      var runAs = root.TryGetProperty("runAs", out var ra) && ra.ValueKind == JsonValueKind.Number
        && ra.TryGetInt32(out var kind) && kind == (int)ScheduleRunAs.SystemForAllTenants
        ? ScheduleRunAs.SystemForAllTenants : ScheduleRunAs.Principal;

      context = new ScheduleFireContext(scheduleId, messageId, occurrenceNumber, authority, claims, eventType) { RunAs = runAs };
      return true;
    } catch (JsonException) {
      return false;   // unparseable metadata is not an occurrence as far as the gate is concerned
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Pre-fire hook threw for schedule {ScheduleId}; proceeding with the fire (fail open)")]
  private static partial void LogHookFailed(ILogger logger, Guid scheduleId, Exception ex);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Pre-fire hook skipped occurrence {OccurrenceId} of schedule {ScheduleId}")]
  private static partial void LogSkipped(ILogger logger, Guid scheduleId, Guid occurrenceId);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Pre-fire hook canceled schedule {ScheduleId} (occurrence {OccurrenceId} dropped)")]
  private static partial void LogCanceled(ILogger logger, Guid scheduleId, Guid occurrenceId);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Pre-fire hook deferred occurrence {OccurrenceId} of schedule {ScheduleId}")]
  private static partial void LogDeferred(ILogger logger, Guid scheduleId, Guid occurrenceId);
}
