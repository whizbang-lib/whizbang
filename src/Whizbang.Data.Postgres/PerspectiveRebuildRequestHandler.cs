// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.MultiStream;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The one handling of a rebuild request (#2344): which locally registered perspectives it names, which of their streams,
/// and where the work runs. <see cref="RebuildPerspectiveCommandReceptor"/> runs it for a <see cref="RebuildPerspectiveCommand"/>
/// that reached this service (an operator's command, broadcast to every service), and the integrity audit runs it directly
/// for a coverage gap it found in this service's own perspective, so that repair never goes on the transport.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Fan-out:</strong> when <c>PerspectiveNames</c> is null or empty, every perspective in
/// <see cref="IPerspectiveRunnerRegistry"/> is rebuilt. Matches the documented API: "Null = all registered perspectives".
/// </para>
/// <para>
/// <strong>Stream filter:</strong> when <c>IncludeStreamIds</c> is non-empty, the rebuilder's
/// <see cref="IPerspectiveRebuilder.RebuildStreamsAsync"/> runs for just those streams. When only
/// <c>ExcludeStreamIds</c> is set, each perspective's own streams less the excluded ones are rebuilt. Otherwise the
/// mode-based method (BlueGreen or InPlace) runs.
/// </para>
/// <para>
/// <strong>Where it runs:</strong> with a multi-stream store, a rebuild of named streams, or an in-place rebuild, is
/// recorded as a run and each stream is rebuilt by the instance that owns it; a whole-perspective blue-green rebuild is
/// handed to the background queue; otherwise it runs here (#1357, #1353).
/// </para>
/// <para>
/// <strong>Recorded:</strong> every rebuild this handling accepts is recorded in the service's operations ledger (#2724),
/// whichever way it runs, under <see cref="OperationIds.ForRebuild"/> of the caller's request id (a fresh id without one):
/// queued for the background worker, running here and finished with its outcome, or routed to a multi-stream run that
/// settles it. This handling is the only way a rebuild is requested, so every caller gets a row without opting in. A
/// request whose operation is already recorded (a redelivered command) is not run again.
/// </para>
/// <para>
/// <strong>Unsupported fields:</strong> <c>FromEventId</c> is logged as a warning and ignored:
/// <see cref="IPerspectiveRebuilder"/> has no partial-range replay API.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rebuild#auto-repair-is-local</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.AuditRepair.cs:TheAuditsRepair_RebuildsItsOwnGap_AndPutsNothingOnTheWireAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/RebuildCommandRoutingTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildPerspectiveCommand_WithIncludeStreamIds_UpdatesOnlyTargetedCursorsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/RebuildRequestsAreRecordedTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RebuildOnAHostWithoutPerspectivesTests.cs</tests>
public sealed partial class PerspectiveRebuildRequestHandler(
    IServiceScopeFactory scopeFactory,
    ILogger logger) : IPerspectiveRebuildRequestHandler {

  /// <inheritdoc />
  public async ValueTask HandleAsync(
      RebuildPerspectiveCommand message,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    _logCommandReceivedIfEnabled(message);

    if (message.FromEventId.HasValue) {
      LogFromEventIdUnsupported(logger, message.FromEventId.Value);
    }

    // Resolve scoped dependencies fresh per invocation. The handler is a singleton (held by the receptor in
    // IReceptorRegistry, and resolved by the integrity audit), so it can't capture IEventStoreQuery or
    // IPerspectiveRunnerRegistry in the constructor: they're driver-scoped.
    await using var scope = scopeFactory.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var rebuilder = sp.GetRequiredService<IPerspectiveRebuilder>();
    // #2718: the registry is generated only for a host with at least one perspective, but this handler runs on every
    // host and an operator's command is broadcast to all of them. No registry is no perspectives: nothing to rebuild here.
    var registeredNames = sp.GetService<IPerspectiveRunnerRegistry>()?.GetRegisteredPerspectives().Select(p => p.ClrTypeName).ToArray()
      ?? [];
    var perspectiveNames = _resolvePerspectiveNames(message.PerspectiveNames, registeredNames);

    _logPerspectiveSelectionDiagnostics(message, perspectiveNames, registeredNames);

    if (perspectiveNames.Length == 0) {
      return;
    }

    var selection = new StreamSelection(message, sp);
    if (selection.NamesStreams) {
      LogStreamFilterApplied(logger, selection.NamedCount, selection.Include is not null ? "Include" : "Exclude");
    }

    // "Selected streams, none named" is refused, never widened. It is almost always a caller that
    // meant to name streams and produced an empty list, and widening it would turn the most
    // targeted request the command offers into the largest thing it can do: a full replay, and a
    // table swap where a swapper is configured. A whole-perspective rebuild is asked for by its
    // own mode. Refused once for the request rather than once per perspective, because the mode
    // and the filter belong to the command, not to any one perspective (#1356).
    if (message.Mode == RebuildMode.SelectedStreams && !selection.NamesStreams) {
      LogSelectedStreamsWithoutStreamIds(logger, perspectiveNames.Length);
      return;
    }

    // The caller's id when it supplied one, so it can find its own rebuild across every service that answered.
    // Otherwise one per service, which still answers "did anything run here" but cannot be correlated across them.
    // What the rebuild may read of the archive travels with the request, to a run on the streams' owners and to the
    // background queue alike (#1931).
    var origin = new RebuildOrigin(
        message.RequestId ?? (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(), RebuildTrigger.Requested, message.RequestedBy) {
      ArchivedData = message.ArchivedData,
    };

    // #1357/#1353: where the work runs. With a multi-stream store, a rebuild of named streams, or an in-place rebuild, is
    // recorded as a run and each stream is rebuilt by the instance that owns it, under that stream's apply lock there; this
    // instance rebuilds nothing itself, so it neither races the owners' live work nor holds the handler for the rebuild.
    // A blue-green rebuild builds and swaps one table, so it stays one job, handed to the background queue so the
    // handler returns at once. Without a store or a queue, the rebuild runs here, as it always has.
    var store = sp.GetService<IMultiStreamCommandStore>();
    var routeToOwners = store is { IsConfigured: true };
    var queue = sp.GetService<RebuildBackgroundQueue>();

    var routing = new RebuildRouting(routeToOwners ? store : null, queue, sp.GetService<IOperationLedgerStore>(), sp, origin, message.RequestId);
    foreach (var perspectiveName in perspectiveNames) {
      cancellationToken.ThrowIfCancellationRequested();
      var streamFilter = await selection.ForAsync(rebuilder, perspectiveName, cancellationToken);
      await _rebuildPerspectiveAsync(rebuilder, perspectiveName, message.Mode, streamFilter, routing, cancellationToken);
    }
  }

  /// <summary>Where one perspective's rebuild runs: a run on the streams' owners, the background queue, or here.</summary>
  private async Task _rebuildPerspectiveAsync(
      IPerspectiveRebuilder rebuilder, string perspectiveName, RebuildMode mode, IReadOnlyList<Guid>? streamFilter,
      RebuildRouting routing, CancellationToken cancellationToken) {
    // One operation per (request, perspective), the same however often the command is delivered: a redelivered command
    // finds its operation (and its run) already recorded instead of rebuilding again.
    var operationId = routing.RequestId is { } requestId
      ? OperationIds.ForRebuild(requestId, perspectiveName)
      : (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    var request = new OperationRequest(operationId, perspectiveName, mode, streamFilter, routing.Origin);
    if (routing.Store is not null && (streamFilter is not null || mode == RebuildMode.InPlace)) {
      var streams = streamFilter ?? await rebuilder.ResolveStreamIdsAsync(perspectiveName, cancellationToken);
      if (streams is not null) {
        // A whole-perspective rebuild is recorded as every stream (null), not as the list its run resolved
        await _recordRunAsync(routing, request, streams, cancellationToken);
        return;
      }
    }
    // #3294: a coverage catch-up walks the store for the perspective's gap streams in batches, so it is one queued job too
    if (streamFilter is null && mode is (RebuildMode.BlueGreen or RebuildMode.CoverageCatchUp) && routing.Queue is not null) {
      if (await routing.Queue.EnqueueAsync(request, cancellationToken)) {
        LogRebuildQueued(logger, perspectiveName, operationId);
      } else {
        LogAlreadyRecorded(logger, perspectiveName, operationId);
      }
      return;
    }
    await _rebuildHereAsync(rebuilder, request, routing.Ledger, routing.Services, cancellationToken);
  }

  /// <summary>
  /// Runs the rebuild here, recorded as running on this instance and finished with its outcome. A rebuild cut short by
  /// the host stopping is handed back to the ledger, where the background worker runs it again; one that throws
  /// otherwise is finished as failed and the error still reaches the caller.
  /// </summary>
  private async Task _rebuildHereAsync(
      IPerspectiveRebuilder rebuilder, OperationRequest request, IOperationLedgerStore? ledger, IServiceProvider services,
      CancellationToken cancellationToken) {
    if (ledger is null) {
      LogPerspectiveRebuildStarting(logger, request.PerspectiveName, request.Mode, request.StreamIds?.Count);
      _logRebuildResult(request.PerspectiveName, await RebuildOperation.RunAsync(services, rebuilder, request, cancellationToken));
      return;
    }
    if (!await ledger.RequestAsync(request, OperationStart.RunHere, cancellationToken)) {
      LogAlreadyRecorded(logger, request.PerspectiveName, request.OperationId);
      return;
    }
    LogPerspectiveRebuildStarting(logger, request.PerspectiveName, request.Mode, request.StreamIds?.Count);
    RebuildResult result;
    try {
      result = await RebuildOperation.RunAsync(services, rebuilder, request, cancellationToken);
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
      await ledger.ReleaseAsync(request.OperationId, CancellationToken.None);
      throw;
    } catch (Exception ex) {
      await ledger.FinishAsync(request.OperationId, OperationState.Failed, null, RebuildOperation.ReasonOf(ex), null, CancellationToken.None);
      throw;
    }
    await RebuildOperation.RecordAsync(ledger, request.OperationId, result);
    _logRebuildResult(request.PerspectiveName, result);
  }

  /// <summary>What a rebuild can be routed to: the multi-stream store when it is configured, the background queue, and
  /// the operations ledger it is recorded in.</summary>
  private sealed record RebuildRouting(
    IMultiStreamCommandStore? Store, RebuildBackgroundQueue? Queue, IOperationLedgerStore? Ledger, IServiceProvider Services,
    RebuildOrigin Origin, Guid? RequestId);

  private async Task _recordRunAsync(
      RebuildRouting routing, OperationRequest request, IReadOnlyList<Guid> streams, CancellationToken cancellationToken) {
    if (streams.Count == 0) {
      // Nothing to rebuild is nothing to do: an empty list is never read as every stream (#1356).
      LogNothingToRoute(logger, request.PerspectiveName);
      return;
    }
    var intake = new MultiStreamCommandIntake<RebuildPerspectiveStreamsCommand>(
      routing.Store!,
      routing.Services.GetService<ILogger<MultiStreamCommandIntake<RebuildPerspectiveStreamsCommand>>>()
        ?? NullLogger<MultiStreamCommandIntake<RebuildPerspectiveStreamsCommand>>.Instance);
    await intake.HandleAsync(new RebuildPerspectiveStreamsCommand(request.OperationId, streams, request.PerspectiveName, request.Origin),
      cancellationToken);
    // Recorded after the run, so the ledger never holds a routed operation whose run is not there yet: the settle
    // abandons one whose run is missing.
    if (routing.Ledger is not null) {
      _ = await routing.Ledger.RequestAsync(request, OperationStart.Routed, cancellationToken);
    }
    LogRebuildRouted(logger, request.PerspectiveName, streams.Count, request.OperationId);
  }

  /// <summary>IsEnabled-guarded "command received" log. Separated so the receptor's HandleAsync
  /// stays linear; the CA1873 pragma stays scoped to where string.Join actually runs.</summary>
  private void _logCommandReceivedIfEnabled(RebuildPerspectiveCommand message) {
#pragma warning disable CA1873 // string.Join is guarded by IsEnabled check.
    if (logger.IsEnabled(LogLevel.Information)) {
      LogCommandReceived(
          logger,
          message.Mode,
          message.PerspectiveNames is null ? "<all-registered>" : string.Join(",", message.PerspectiveNames),
          message.IncludeStreamIds?.Length ?? 0,
          message.ExcludeStreamIds?.Length ?? 0,
          message.FromEventId);
    }
#pragma warning restore CA1873
  }

  /// <summary>Emits the "skipped not owned", "selected", and "nothing to rebuild" logs. Keeps
  /// the CA1873 pragma local and lets HandleAsync return cleanly when the selection is empty.</summary>
  private void _logPerspectiveSelectionDiagnostics(
      RebuildPerspectiveCommand message, string[] perspectiveNames, string[] registeredNames) {
#pragma warning disable CA1873 // string.Join calls are guarded by explicit IsEnabled checks above each LogXxx call.
    if (message.PerspectiveNames is { Length: > 0 } && logger.IsEnabled(LogLevel.Information)) {
      var skipped = message.PerspectiveNames.Except(perspectiveNames).ToArray();
      if (skipped.Length > 0) {
        LogPerspectivesSkippedNotOwned(logger, string.Join(",", skipped),
            string.Join(",", registeredNames));
      }
    }

    if (perspectiveNames.Length == 0) {
      if (logger.IsEnabled(LogLevel.Warning)) {
        LogNoPerspectivesToRebuild(logger, message.PerspectiveNames is null,
            string.Join(",", registeredNames));
      }
      return;
    }

    if (logger.IsEnabled(LogLevel.Information)) {
      LogPerspectivesSelected(logger, perspectiveNames.Length, string.Join(",", perspectiveNames));
    }
#pragma warning restore CA1873
  }

  /// <summary>Paired success/failure log from the rebuild loop body.</summary>
  private void _logRebuildResult(string perspectiveName, RebuildResult result) {
    if (!result.Success) {
      LogRebuildFailed(logger, perspectiveName, result.Error ?? "(no error message)");
    } else {
      LogRebuildSucceeded(logger, perspectiveName, result.StreamsProcessed, result.Duration.TotalMilliseconds);
    }
  }

  private static string[] _resolvePerspectiveNames(
      string[]? requested, string[] registeredNames) {
    // System commands broadcast to every service via SharedTopicInboxStrategy: each service
    // receives this command and independently decides which perspectives IT owns. The
    // receptor always intersects the requested set with the local registry so a service only
    // rebuilds what it actually hosts. No central ownership / dispatch is required.
    if (requested is { Length: > 0 }) {
      var requestedSet = new HashSet<string>(requested);
      return [.. registeredNames.Where(requestedSet.Contains)];
    }

    // Null / empty → fan out to every locally registered perspective.
    return registeredNames;
  }

  /// <summary>
  /// The streams a rebuild command names: the caller's own list, or each perspective's own streams less the excluded
  /// ones. An exclusion used to be taken from every distinct stream in the event store, whatever events it held, and
  /// recorded as a run for every perspective, so most of each run's streams were rebuilds with nothing to do and the
  /// list held every stream id in memory twice. The whole store is listed only for a rebuilder that cannot list a
  /// perspective's streams, and then once per command.
  /// </summary>
  private sealed class StreamSelection(RebuildPerspectiveCommand message, IServiceProvider services) {
    private List<Guid>? _everyStream;

    public Guid[]? Include { get; } = message.IncludeStreamIds is { Length: > 0 } include ? include : null;

    private readonly HashSet<Guid>? _exclude = message.IncludeStreamIds is not { Length: > 0 } && message.ExcludeStreamIds is { Length: > 0 } exclude
      ? [.. exclude]
      : null;

    public bool NamesStreams => Include is not null || _exclude is not null;

    // Read only when NamesStreams, so one of the two lists is there
    public int NamedCount => Include?.Length ?? _exclude!.Count;

    public async Task<IReadOnlyList<Guid>?> ForAsync(IPerspectiveRebuilder rebuilder, string perspectiveName, CancellationToken cancellationToken) {
      if (Include is not null || _exclude is null) {
        return Include;
      }
      var streams = await rebuilder.ResolveStreamIdsAsync(perspectiveName, cancellationToken)
        ?? await _everyStreamAsync(cancellationToken);
      return [.. streams.Where(id => !_exclude.Contains(id))];
    }

    private async Task<IReadOnlyList<Guid>> _everyStreamAsync(CancellationToken cancellationToken) {
      if (_everyStream is not null) {
        return _everyStream;
      }
      var query = services.GetRequiredService<IEventStoreQuery>().Query.Select(e => e.StreamId).Distinct();
      var everyStream = new List<Guid>();
      if (query is IAsyncEnumerable<Guid> asyncEnumerable) {
        await foreach (var id in asyncEnumerable.WithCancellation(cancellationToken)) {
          everyStream.Add(id);
        }
      } else {
        everyStream.AddRange(query);
      }
      _everyStream = everyStream;
      return everyStream;
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
      Message = "RebuildPerspectiveCommand received: Mode={Mode}, PerspectiveNames=[{RequestedNames}], IncludeStreamIds count={IncludeCount}, ExcludeStreamIds count={ExcludeCount}, FromEventId={FromEventId}")]
  private static partial void LogCommandReceived(ILogger logger, RebuildMode mode,
      string requestedNames, int includeCount, int excludeCount, long? fromEventId);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Perspectives skipped (not locally owned by this service): [{Skipped}]. Locally registered: [{Registered}]")]
  private static partial void LogPerspectivesSkippedNotOwned(ILogger logger, string skipped, string registered);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Selected {Count} perspective(s) to rebuild: [{Names}]")]
  private static partial void LogPerspectivesSelected(ILogger logger, int count, string names);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "RebuildPerspectiveCommand has nothing to rebuild on this service (fanout={FanOut}). Locally registered perspectives: [{Registered}]")]
  private static partial void LogNoPerspectivesToRebuild(ILogger logger, bool fanOut, string registered);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Applying stream filter: {Count} stream(s) ({Source})")]
  private static partial void LogStreamFilterApplied(ILogger logger, int count, string source);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Starting rebuild of perspective {PerspectiveName} (Mode={Mode}, StreamFilterCount={StreamFilterCount})")]
  private static partial void LogPerspectiveRebuildStarting(ILogger logger, string perspectiveName,
      RebuildMode mode, int? streamFilterCount);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "RebuildPerspectiveCommand.FromEventId={FromEventId} is set but IPerspectiveRebuilder has no partial-range replay API; the value is ignored and the rebuild replays from event zero.")]
  private static partial void LogFromEventIdUnsupported(ILogger logger, long fromEventId);

  [LoggerMessage(Level = LogLevel.Warning,
      Message = "RebuildPerspectiveCommand refused: Mode=SelectedStreams names no streams (IncludeStreamIds is empty or absent, and no ExcludeStreamIds narrowed the set), so there is nothing to rebuild. {PerspectiveCount} locally owned perspective(s) were left untouched. This is not widened to a full rebuild; ask for one with Mode=BlueGreen or Mode=InPlace.")]
  private static partial void LogSelectedStreamsWithoutStreamIds(ILogger logger, int perspectiveCount);

  [LoggerMessage(Level = LogLevel.Information,
      Message = "Rebuilt perspective {PerspectiveName}: {StreamsProcessed} streams in {ElapsedMs}ms")]
  private static partial void LogRebuildSucceeded(ILogger logger, string perspectiveName, int streamsProcessed, double elapsedMs);

  [LoggerMessage(Level = LogLevel.Error,
      Message = "Rebuild of perspective {PerspectiveName} failed: {Error}")]
  private static partial void LogRebuildFailed(ILogger logger, string perspectiveName, string error);

  [LoggerMessage(EventId = 20, Level = LogLevel.Information,
    Message = "Rebuild of {PerspectiveName} recorded as multi-stream run {RunId} over {StreamCount} stream(s); each stream is rebuilt by its owner.")]
  static partial void LogRebuildRouted(ILogger logger, string perspectiveName, int streamCount, Guid runId);

  [LoggerMessage(EventId = 21, Level = LogLevel.Information,
    Message = "Blue-green rebuild of {PerspectiveName} queued in the operations ledger for the background rebuild worker (operation {OperationId}).")]
  static partial void LogRebuildQueued(ILogger logger, string perspectiveName, Guid operationId);

  [LoggerMessage(EventId = 22, Level = LogLevel.Warning,
    Message = "Rebuild of {PerspectiveName} names no streams; nothing is recorded (an empty list is never every stream).")]
  static partial void LogNothingToRoute(ILogger logger, string perspectiveName);

  [LoggerMessage(EventId = 23, Level = LogLevel.Information,
    Message = "Rebuild of {PerspectiveName} is already recorded as operation {OperationId}; a repeated request is not run again.")]
  static partial void LogAlreadyRecorded(ILogger logger, string perspectiveName, Guid operationId);
}
