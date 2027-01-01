// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for the dispatch of collective events (set-mutation descriptors).
/// Composite events are counted on their own meter, by <see cref="CompositeMetrics"/>
/// (<c>whizbang.composites.*</c>). Each collective dispatch has:
/// </summary>
/// <list type="bullet">
///   <item><description>A measurable duration.</description></item>
///   <item><description>A fan-out factor: the rows it affected.</description></item>
///   <item><description>It can fail; failures classify into a small enum of <c>error_class</c> values.</description></item>
/// </list>
/// <remarks>
/// <para>
/// Meter name: <c>Whizbang.EventCategories</c>. All instruments take a
/// <c>category</c> tag, whose only value is <c>collective</c>. Additional tags (<c>event_type</c>,
/// <c>event_namespace</c>, <c>scope_kind</c>, <c>model_type</c>,
/// <c>error_class</c>) are added at the call site only where the
/// value is already in scope — no extra reflection, no extra lookups,
/// no new fields.
/// </para>
/// <para>
/// <strong>Tag cardinality safety.</strong>
/// <c>event_type</c> is the FQN (bounded by the application's deployed
/// event types). <c>event_namespace</c> is the namespace portion
/// (much lower cardinality, useful for cross-team dashboards).
/// <c>scope_kind</c> and <c>category</c> are very low cardinality
/// (handful of values). <c>model_type</c> is bounded by the perspective
/// count. None of the tags carry stream / tenant / instance ids — those
/// would explode cardinality.
/// </para>
/// </remarks>
/// <docs>operations/observability/metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/EventCategoryMetricsTests.cs</tests>
public sealed class EventCategoryMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.EventCategories";
#pragma warning restore CA1707

  /// <summary>
  /// Duration (ms) of <c>CollectiveDispatcher.DispatchAsync</c>. Tags:
  /// <c>category</c>, <c>event_type</c>, <c>event_namespace</c>.
  /// </summary>
  public Histogram<double> DispatchDuration { get; }

  /// <summary>
  /// Fan-out factor: the affected-row count. One bucketed observation
  /// per successful dispatch. Tags: <c>category</c>, <c>event_type</c>,
  /// <c>event_namespace</c>, <c>model_type</c>.
  /// </summary>
  public Histogram<int> Fanout { get; }

  /// <summary>
  /// Counter of collective dispatches. Tags: <c>category</c>,
  /// <c>event_type</c>, <c>event_namespace</c>, <c>scope_kind</c>.
  /// </summary>
  public PassiveCounter<long> Dispatched { get; }

  /// <summary>
  /// Counter of dispatch failures. Tags: <c>category</c>,
  /// <c>event_type</c>, <c>event_namespace</c>, <c>error_class</c>
  /// (e.g. <c>resolver_missing</c>, <c>executor_missing</c>,
  /// <c>sql_exception</c>, <c>unknown</c>).
  /// </summary>
  public PassiveCounter<long> Errors { get; }

  /// <summary>
  /// Counter of system events a fire-and-forget emit failed to store (#1555), so a lost security
  /// record is visible even where its log line is not. Instrument
  /// <c>whizbang.system_events.emit_failures</c>; tag: <c>event_type</c> (the system event's type
  /// name). See <c>SystemEventFireAndForget</c>.
  /// </summary>
  public PassiveCounter<long> SystemEventEmitFailures { get; }

  private static readonly string[] _categories = [Categories.COLLECTIVE];

  /// <summary>
  /// Initializes the metrics group.
  /// </summary>
  /// <param name="whizbangMetrics">The shared metrics factory providing the meter.</param>
  public EventCategoryMetrics(WhizbangMetrics whizbangMetrics) {
    ArgumentNullException.ThrowIfNull(whizbangMetrics);
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    DispatchDuration = meter.CreateHistogram<double>(
      "whizbang.event_category.dispatch.duration",
      "ms",
      "Duration of a collective event's dispatch");

    Fanout = meter.CreateHistogram<int>(
      "whizbang.event_category.fanout",
      description: "Rows a collective event's dispatch affected");

    Dispatched = meter.CreatePassiveCounter<long>(
      "whizbang.event_category.dispatched",
      description: "Collective event dispatches");

    Errors = meter.CreatePassiveCounter<long>(
      "whizbang.event_category.errors",
      description: "Collective event dispatch failures");

    SystemEventEmitFailures = meter.CreatePassiveCounter<long>(
      "whizbang.system_events.emit_failures",
      description: "System events a fire-and-forget emit failed to store, by event type");

    // Issue #711: closed tag domains exist at zero from construction (see PassiveCounter).
    Dispatched.Touch(Tags.CATEGORY, _categories);
    Errors.Touch(Tags.CATEGORY, _categories);
  }

  /// <summary>
  /// Well-known tag keys used by this metric group. Centralized as
  /// constants so call sites don't drift on spelling.
  /// </summary>
#pragma warning disable CA1707
  public static class Tags {
    /// <summary>Always <c>collective</c>.</summary>
    public const string CATEGORY = "category";
    /// <summary>The event payload's CLR <c>FullName</c>.</summary>
    public const string EVENT_TYPE = "event_type";
    /// <summary>The event payload's CLR <c>Namespace</c>.</summary>
    public const string EVENT_NAMESPACE = "event_namespace";
    /// <summary>The resolver discriminator (e.g. <c>tenant</c>).</summary>
    public const string SCOPE_KIND = "scope_kind";
    /// <summary>The perspective's <c>TModel</c> name.</summary>
    public const string MODEL_TYPE = "model_type";
    /// <summary>One of a small enum of failure-classification strings.</summary>
    public const string ERROR_CLASS = "error_class";
  }
#pragma warning restore CA1707

  /// <summary>
  /// Well-known values for the <see cref="Tags.CATEGORY"/> tag. Keep
  /// short and stable — changing them requires updating downstream
  /// dashboards.
  /// </summary>
#pragma warning disable CA1707
  public static class Categories {
    /// <summary>An <c>ICollectiveEvent</c> dispatched through <c>ICollectiveDispatcher</c>.</summary>
    public const string COLLECTIVE = "collective";
    /// <summary>Never recorded. Composite events are counted by <see cref="CompositeMetrics"/>.</summary>
    [Obsolete("Nothing records this category. Composite events are counted by the whizbang.composites.* instruments (CompositeMetrics). Will be removed in the next major.")]
    public const string COMPOSITE = "composite";
  }
#pragma warning restore CA1707

  /// <summary>
  /// Well-known values for the <see cref="Tags.ERROR_CLASS"/> tag.
  /// </summary>
#pragma warning disable CA1707
  public static class ErrorClasses {
    /// <summary>No <c>ICollectiveScopeResolver</c> registered for the event's <c>ScopeKind</c>.</summary>
    public const string RESOLVER_MISSING = "resolver_missing";
    /// <summary>No <c>ICollectiveEventExecutor</c> registered for the entry's <c>ModelType</c>.</summary>
    public const string EXECUTOR_MISSING = "executor_missing";
    /// <summary>Never recorded. Composite events are counted by <see cref="CompositeMetrics"/>.</summary>
    [Obsolete("Nothing records this error class. Composite events are counted by the whizbang.composites.* instruments (CompositeMetrics). Will be removed in the next major.")]
    public const string EXPANSION_LIMIT_EXCEEDED = "expansion_limit_exceeded";
    /// <summary>Catch-all for SQL provider exceptions.</summary>
    public const string SQL_EXCEPTION = "sql_exception";
    /// <summary>Anything else.</summary>
    public const string UNKNOWN = "unknown";
  }
#pragma warning restore CA1707
}
