// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Default <see cref="ICollectiveDispatcher"/>. Composes the four
/// moving parts from Slices 4–7a + 7b's executor layer into one call:
/// </summary>
/// <list type="number">
///   <item><description>Find the right <see cref="ICollectiveScopeResolver"/> by <see cref="ICollectiveScope.ScopeKind"/>. A missing resolver for the event's scope kind is a configuration bug — throws <see cref="InvalidOperationException"/>.</description></item>
///   <item><description>Find every <see cref="CollectiveApplyEntry"/> whose <see cref="CollectiveApplyEntry.EventType"/> matches the event's runtime type. Zero matches is a no-op (producers may emit events before a consumer perspective is deployed).</description></item>
///   <item><description>For each entry: find the <see cref="ICollectiveEventExecutor"/> by <see cref="ICollectiveEventExecutor.ModelType"/> (missing executor is a configuration bug — throws), resolve the handler instance from <see cref="IServiceProvider"/>, and call <see cref="ICollectiveEventExecutor.ApplyAsync"/>.</description></item>
///   <item><description>Aggregate the affected-row counts into a single <see cref="CollectiveDispatchResult"/>.</description></item>
/// </list>
/// <remarks>
/// <para>
/// Registered by the driver's collective registration (<c>AddCollectiveEventsEFCore</c>, <c>AddCollectiveEventsDapper</c>),
/// which hands it every assembly's handlers from the container (#2238). Wired by hand, it reads the same:
/// </para>
/// <code>
/// services.AddSingleton&lt;ICollectiveDispatcher&gt;(sp =&gt; new CollectiveDispatcher(
///   sp,
///   sp.GetCollectiveApplyEntries(),
///   sp.GetServices&lt;ICollectiveScopeResolver&gt;().ToList(),
///   sp.GetServices&lt;ICollectiveEventExecutor&gt;().ToList(),
///   sp.GetService&lt;EventCategoryMetrics&gt;()));
/// </code>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_OneEntry_InvokesExecutorOnceAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_TwoEntriesSameEventDifferentModels_FansOutAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_NoMatchingEntry_ReturnsZeroAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_NoResolverForScopeKind_ThrowsAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_NoExecutorForModelType_ThrowsAsync</tests>
public sealed class CollectiveDispatcher : ICollectiveDispatcher {
  private readonly IServiceProvider _services;
  private readonly IReadOnlyList<CollectiveApplyEntry> _entries;
  private readonly IReadOnlyList<ICollectiveScopeResolver> _resolvers;
  private readonly IReadOnlyList<ICollectiveEventExecutor> _executors;
  private readonly EventCategoryMetrics? _metrics;

  /// <summary>
  /// The source the dispatch span is started on. Internal so a test can hand in a source no listener
  /// samples: the shared source has a listener whenever any test in the process is capturing spans,
  /// so whether the span exists would otherwise depend on what else is running.
  /// </summary>
  internal global::System.Diagnostics.ActivitySource ActivitySource { get; init; } = WhizbangActivitySource.Tracing;

  /// <summary>
  /// Creates a dispatcher.
  /// </summary>
  /// <param name="services">For resolving handler instances by <see cref="CollectiveApplyEntry.HandlerType"/>.</param>
  /// <param name="entries">The handlers, normally every assembly's (<see cref="CollectiveApplyRegistryServiceCollectionExtensions.GetCollectiveApplyEntries"/>).</param>
  /// <param name="resolvers">All <see cref="ICollectiveScopeResolver"/> instances registered in DI.</param>
  /// <param name="executors">All <see cref="ICollectiveEventExecutor"/> instances registered in DI (one per <c>TModel</c>).</param>
  /// <param name="metrics">Optional cross-cutting metrics. When null, recording is a no-op.</param>
  public CollectiveDispatcher(
      IServiceProvider services,
      IReadOnlyList<CollectiveApplyEntry> entries,
      IReadOnlyList<ICollectiveScopeResolver> resolvers,
      IReadOnlyList<ICollectiveEventExecutor> executors,
      EventCategoryMetrics? metrics = null) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(entries);
    ArgumentNullException.ThrowIfNull(resolvers);
    ArgumentNullException.ThrowIfNull(executors);
    _services = services;
    _entries = entries;
    _resolvers = resolvers;
    _executors = executors;
    _metrics = metrics;
  }

  /// <inheritdoc />
  public async Task<CollectiveDispatchResult> DispatchAsync(
      ICollectiveEvent evt,
      Guid collectiveEventId,
      object dbContextOrSession,
      Func<CancellationToken, ValueTask>? onBatchApplied = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(evt);
    ArgumentNullException.ThrowIfNull(dbContextOrSession);

    // #2620: a fan-out is tagged with the foreign event it carries, so its spans and metrics name the event that changed.
    var eventType = evt is FanOutCollectiveEvent fanOut ? fanOut.Event.GetType() : evt.GetType();
    var eventTypeName = TypeNameFormatter.DisplayName(eventType);
    var eventNamespace = TypeNameFormatter.NamespaceOf(eventType) ?? string.Empty;

    // OTel span for the whole fan-out: this is what surfaces a single slow collective event in a trace
    // (the metrics tag event_type/namespace too, but a span shows the duration + causal parent). Tagged the
    // same way as the metrics so trace and metric views line up. Child spans (per-model apply, per-batch) are
    // created by the driver adapters and nest under this via Activity.Current.
    using var activity = ActivitySource.StartActivity("Collective Dispatch", ActivityKind.Internal);
    if (activity is not null) {
      activity.SetTag(TAG_EVENT_TYPE, eventTypeName);
      activity.SetTag(TAG_EVENT_NAMESPACE, eventNamespace);
      activity.SetTag(TAG_SCOPE_KIND, evt.Scope.ScopeKind);
      activity.SetTag(TAG_EVENT_ID, collectiveEventId);
    }

    var matchingEntries = _entries.Where(e => e.AppliesTo(evt)).ToList();
    if (matchingEntries.Count == 0) {
      activity?.SetTag(TAG_HANDLER_COUNT, 0);
      // No perspective subscribed — not an error. Still increment the
      // dispatched counter so dashboards see the producer activity even
      // when consumers haven't caught up.
      _metrics?.Dispatched.Add(1,
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.SCOPE_KIND, evt.Scope.ScopeKind));
      return new CollectiveDispatchResult(HandlerCount: 0, AffectedRowCount: 0);
    }

    var sw = _metrics is null ? null : Stopwatch.StartNew();

    ICollectiveScopeResolver resolver;
    try {
      // Resolver lookup happens once per dispatch (every entry that
      // matched the event type shares the event's scope kind).
      resolver = _resolveResolver(evt.Scope.ScopeKind);
    } catch (InvalidOperationException) {
      _metrics?.Errors.Add(1,
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.ERROR_CLASS, EventCategoryMetrics.ErrorClasses.RESOLVER_MISSING));
      throw;
    }

    _metrics?.Dispatched.Add(1,
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.SCOPE_KIND, evt.Scope.ScopeKind));

    var totalAffectedRows = 0;
    var changed = new Dictionary<Type, IReadOnlyList<string>>();
    try {
      foreach (var entry in matchingEntries) {
        ICollectiveEventExecutor executor;
        try {
          executor = _resolveExecutor(entry.ModelType);
        } catch (InvalidOperationException) {
          _metrics?.Errors.Add(1,
            new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
            new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
            new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
            new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.ERROR_CLASS, EventCategoryMetrics.ErrorClasses.EXECUTOR_MISSING));
          throw;
        }

        var handler = _services.GetRequiredService(entry.HandlerType);
        var affected = await executor.ApplyAsync(
          _recordingChanges(entry, changed), handler, evt, resolver, dbContextOrSession, collectiveEventId, onBatchApplied,
          cancellationToken)
          .ConfigureAwait(false);
        totalAffectedRows += affected;

        _metrics?.Fanout.Record(affected,
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.MODEL_TYPE, TypeNameFormatter.ForLog(entry.ModelType)));
      }
    } catch (Exception ex) when (ex is not InvalidOperationException && ex is not OperationCanceledException) {
      activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
      _metrics?.Errors.Add(1,
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace),
        new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.ERROR_CLASS, EventCategoryMetrics.ErrorClasses.SQL_EXCEPTION));
      throw;
    } finally {
      if (sw is not null) {
        sw.Stop();
        // The stopwatch is started only when metrics are wired, and _metrics is readonly.
        _metrics!.DispatchDuration.Record(sw.Elapsed.TotalMilliseconds,
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, eventTypeName),
          new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_NAMESPACE, eventNamespace));
      }
    }

    if (activity is not null) {
      activity.SetTag(TAG_HANDLER_COUNT, matchingEntries.Count);
      activity.SetTag(TAG_AFFECTED_ROWS, totalAffectedRows);
    }

    return new CollectiveDispatchResult(
      HandlerCount: matchingEntries.Count,
      AffectedRowCount: totalAffectedRows) {
      ChangedProperties = changed,
    };
  }

  /// <inheritdoc/>
  /// <remarks>
  /// The executor of the entry's model and the resolver of the collective's scope kind are the ones
  /// <see cref="DispatchAsync"/> uses. A missing one is no fingerprint (null), never an error: the comparison it feeds is
  /// a report, and a replay must not fail for it.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherFingerprintTests.cs</tests>
  public Task<CollectiveSpecFingerprints?> FingerprintAsync(
      CollectiveApplyEntry entry, ICollectiveEvent evt, object dbContextOrSession, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(evt);
    ArgumentNullException.ThrowIfNull(dbContextOrSession);
    var resolver = _resolvers.FirstOrDefault(r => r.ScopeKind == evt.Scope.ScopeKind);
    var executor = _executors.FirstOrDefault(e => e.ModelType == entry.ModelType);
    if (resolver is null || executor is null) {
      return Task.FromResult<CollectiveSpecFingerprints?>(null);
    }
    var handler = _services.GetRequiredService(entry.HandlerType);
    return executor.FingerprintAsync(entry, handler, evt, resolver, dbContextOrSession, cancellationToken);
  }

  // The executor asks the entry for its spec exactly once, so the spec's setters are read as it hands it over, without
  // calling the handler a second time and without any driver knowing about it (#1045). Two handlers for one model add
  // their properties together.
  private static CollectiveApplyEntry _recordingChanges(
      CollectiveApplyEntry entry, Dictionary<Type, IReadOnlyList<string>> changed) =>
    entry with {
      Invoker = (handler, evt, query) => {
        var spec = entry.Invoker(handler, evt, query);
        if (spec is ICollectiveSpecSetters setters) {
          var properties = CollectiveChangedProperties.Of(setters.UntypedSetters);
          changed[entry.ModelType] = changed.TryGetValue(entry.ModelType, out var earlier)
            ? [.. earlier.Union(properties, StringComparer.Ordinal)]
            : properties;
        }
        return spec;
      },
    };

  // Span tag keys — mirror the EventCategoryMetrics dimensions so trace + metric views line up.
  private const string TAG_EVENT_TYPE = "whizbang.collective.event_type";
  private const string TAG_EVENT_NAMESPACE = "whizbang.collective.event_namespace";
  private const string TAG_SCOPE_KIND = "whizbang.collective.scope_kind";
  private const string TAG_EVENT_ID = "whizbang.collective.event_id";
  private const string TAG_HANDLER_COUNT = "whizbang.collective.handler_count";
  private const string TAG_AFFECTED_ROWS = "whizbang.collective.affected_rows";

  private ICollectiveScopeResolver _resolveResolver(string scopeKind) {
    foreach (var r in _resolvers) {
      if (r.ScopeKind == scopeKind) {
        return r;
      }
    }
    throw new InvalidOperationException(
      $"No ICollectiveScopeResolver registered for ScopeKind='{scopeKind}'. Register one in DI for this scope kind, or stop emitting collective events with this scope.");
  }

  private ICollectiveEventExecutor _resolveExecutor(Type modelType) {
    foreach (var e in _executors) {
      if (e.ModelType == modelType) {
        return e;
      }
    }
    throw new InvalidOperationException(
      $"No ICollectiveEventExecutor registered for ModelType='{TypeNameFormatter.DisplayName(modelType)}'. Register an EFCoreCollectiveEventExecutor<{TypeNameFormatter.ForLog(modelType)}> (or driver-equivalent) for each TModel that has a [CollectiveApplyFor] handler.");
  }
}
