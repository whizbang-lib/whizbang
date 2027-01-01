// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// Locks the <see cref="EventCategoryMetrics"/> shape and recording
/// behavior. The class is the cross-cutting metrics seam for
/// collective events; composites have <see cref="CompositeMetrics"/>. Changing the
/// instrument names, meter name, or tag keys would break consumer
/// dashboards.
/// </summary>
/// <docs>operations/observability/metrics</docs>
[Category("Core")]
[Category("Observability")]
public class EventCategoryMetricsTests {

  // ── Identity ───────────────────────────────────────────────────────────

  [Test]
  public async Task EventCategoryMetrics_MeterName_IsWhizbangEventCategoriesAsync() {
    var meterName = EventCategoryMetrics.METER_NAME;
    await Assert.That(meterName).IsEqualTo("Whizbang.EventCategories")
      .Because("Renaming the meter changes the OTLP export. Downstream dashboards / Grafana scrape configs depend on the value.");
  }

  // ── Constructor wires every instrument ────────────────────────────────

  [Test]
  public async Task EventCategoryMetrics_Constructor_CreatesAllInstrumentsAsync() {
    var metrics = new EventCategoryMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

    await Assert.That(metrics.DispatchDuration).IsNotNull();
    await Assert.That(metrics.Fanout).IsNotNull();
    await Assert.That(metrics.Dispatched).IsNotNull();
    await Assert.That(metrics.Errors).IsNotNull();
  }

  [Test]
  public async Task EventCategoryMetrics_NullFactory_ThrowsArgumentNullAsync() {
    await Assert.That(() => new EventCategoryMetrics(null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  // ── Tag-key constants (drift protection) ──────────────────────────────

  [Test]
  public async Task EventCategoryMetrics_TagKeys_AreStableAcrossReleasesAsync() {
    var category = EventCategoryMetrics.Tags.CATEGORY;
    var eventType = EventCategoryMetrics.Tags.EVENT_TYPE;
    var eventNamespace = EventCategoryMetrics.Tags.EVENT_NAMESPACE;
    var scopeKind = EventCategoryMetrics.Tags.SCOPE_KIND;
    var modelType = EventCategoryMetrics.Tags.MODEL_TYPE;
    var errorClass = EventCategoryMetrics.Tags.ERROR_CLASS;

    await Assert.That(category).IsEqualTo("category");
    await Assert.That(eventType).IsEqualTo("event_type");
    await Assert.That(eventNamespace).IsEqualTo("event_namespace");
    await Assert.That(scopeKind).IsEqualTo("scope_kind");
    await Assert.That(modelType).IsEqualTo("model_type");
    await Assert.That(errorClass).IsEqualTo("error_class")
      .Because("Tag keys are part of the OTLP contract. Renaming requires coordinated downstream dashboard changes.");
  }

  [Test]
  public async Task EventCategoryMetrics_CategoryValues_AreStableAcrossReleasesAsync() {
    var collective = EventCategoryMetrics.Categories.COLLECTIVE;
    await Assert.That(collective).IsEqualTo("collective");
  }

  /// <summary>
  /// Only a category that something records exists at zero (#3466). Composite expansion is counted by
  /// <see cref="CompositeMetrics"/>; a composite series here stayed at zero and read as "no composites, no failures".
  /// </summary>
  [Test]
  public async Task EventCategoryMetrics_AtStart_OnlyTheCollectiveSeriesExistAsync() {
    using var factory = new TestMeterFactory();
    _ = new EventCategoryMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    foreach (var instrument in new[] { "whizbang.event_category.dispatched", "whizbang.event_category.errors" }) {
      var categories = helper.GetByName(instrument).Where(m => m.Tags.ContainsKey("category")).Select(m => m.Tags["category"]);
      await Assert.That(categories).IsEquivalentTo(["collective"]);
    }
  }

  [Test]
  public async Task EventCategoryMetrics_ErrorClassValues_AreStableAcrossReleasesAsync() {
    var resolverMissing = EventCategoryMetrics.ErrorClasses.RESOLVER_MISSING;
    var executorMissing = EventCategoryMetrics.ErrorClasses.EXECUTOR_MISSING;
    var sqlException = EventCategoryMetrics.ErrorClasses.SQL_EXCEPTION;
    var unknown = EventCategoryMetrics.ErrorClasses.UNKNOWN;
    await Assert.That(resolverMissing).IsEqualTo("resolver_missing");
    await Assert.That(executorMissing).IsEqualTo("executor_missing");
    await Assert.That(sqlException).IsEqualTo("sql_exception");
    await Assert.That(unknown).IsEqualTo("unknown");
  }

  // ── Recording roundtrip ───────────────────────────────────────────────

  [Test]
  public async Task EventCategoryMetrics_Dispatched_RecordedWithTagsAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new EventCategoryMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.Dispatched.Add(1,
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.EVENT_TYPE, "MyApp.ArchiveJobsCollectiveEvent"),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.SCOPE_KIND, "tenant"));

    var measurements = helper.GetByName("whizbang.event_category.dispatched");
    var dispatched = measurements.Where(m => m.Tags.GetValueOrDefault("event_type") == "MyApp.ArchiveJobsCollectiveEvent").ToList();
    await Assert.That(dispatched).Count().IsEqualTo(1);
    await Assert.That(dispatched[0].Value).IsEqualTo(1.0);
    await Assert.That(dispatched[0].Tags["category"]).IsEqualTo("collective");
    await Assert.That(dispatched[0].Tags["scope_kind"]).IsEqualTo("tenant");
  }

  [Test]
  public async Task EventCategoryMetrics_Fanout_RecordedWithModelTypeTagAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new EventCategoryMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(EventCategoryMetrics.METER_NAME);

    metrics.Fanout.Record(42,
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.MODEL_TYPE, "JobModel"));

    var measurements = helper.GetByName("whizbang.event_category.fanout");
    await Assert.That(measurements).IsNotEmpty();
    await Assert.That(measurements[0].Value).IsEqualTo(42.0);
    await Assert.That(measurements[0].Tags["model_type"]).IsEqualTo("JobModel");
  }

  [Test]
  public async Task EventCategoryMetrics_Errors_RecordedWithErrorClassTagAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new EventCategoryMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.Errors.Add(1,
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.CATEGORY, EventCategoryMetrics.Categories.COLLECTIVE),
      new KeyValuePair<string, object?>(EventCategoryMetrics.Tags.ERROR_CLASS, EventCategoryMetrics.ErrorClasses.RESOLVER_MISSING));

    var measurements = helper.GetByName("whizbang.event_category.errors");
    var errors = measurements.Where(m => m.Tags.GetValueOrDefault("error_class") == "resolver_missing").ToList();
    await Assert.That(errors).Count().IsEqualTo(1);
    await Assert.That(errors[0].Value).IsEqualTo(1.0);
    await Assert.That(errors[0].Tags["category"]).IsEqualTo("collective");
  }
}
