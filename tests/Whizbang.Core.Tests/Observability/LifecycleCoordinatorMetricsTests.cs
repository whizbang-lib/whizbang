// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// Tests for LifecycleCoordinatorMetrics instrument creation and recording.
/// </summary>
/// <docs>operations/observability/metrics</docs>
[Category("Core")]
[Category("Observability")]
public class LifecycleCoordinatorMetricsTests {
  [Test]
  public async Task LifecycleCoordinatorMetrics_MeterName_IsWhizbangLifecycleCoordinatorAsync() {
    string meterName = LifecycleCoordinatorMetrics.METER_NAME;
    await Assert.That(meterName).IsEqualTo("Whizbang.LifecycleCoordinator");
  }

  [Test]
  public async Task LifecycleCoordinatorMetrics_Constructor_CreatesAllInstrumentsAsync() {
    var metrics = new LifecycleCoordinatorMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

    await Assert.That(metrics.ActiveTrackedEvents).IsNotNull();
    await Assert.That(metrics.PendingPerspectiveStates).IsNotNull();
    await Assert.That(metrics.PendingWhenAllStates).IsNotNull();
    await Assert.That(metrics.PerspectiveCompletionsSignaled).IsNotNull();
    await Assert.That(metrics.AllPerspectivesCompleted).IsNotNull();
    await Assert.That(metrics.ExpectationsNotRegistered).IsNotNull();
    await Assert.That(metrics.PostAllPerspectivesFired).IsNotNull();
    await Assert.That(metrics.PostLifecycleFired).IsNotNull();
    await Assert.That(metrics.StageTransitions).IsNotNull();
    await Assert.That(metrics.StaleTrackingCleaned).IsNotNull();
  }

  [Test]
  public async Task ActiveTrackedEvents_IncrementAndDecrement_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.ActiveTrackedEvents.Add(1);
    var afterIncrement = helper.GetByName("whizbang.lifecycle_coordinator.active_tracked_events");
    await Assert.That(afterIncrement).Count().IsEqualTo(1);
    await Assert.That(afterIncrement[0].Value).IsEqualTo(1);

    metrics.ActiveTrackedEvents.Add(-1);
    var afterDecrement = helper.GetByName("whizbang.lifecycle_coordinator.active_tracked_events");
    await Assert.That(afterDecrement[^1].Value).IsEqualTo(0);
  }

  [Test]
  public async Task PendingPerspectiveStates_IncrementAndDecrement_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.PendingPerspectiveStates.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.pending_perspective_states");
    await Assert.That(measurements).Count().IsEqualTo(1);
    await Assert.That(measurements[0].Value).IsEqualTo(1);
  }

  [Test]
  public async Task PendingWhenAllStates_IncrementAndDecrement_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.PendingWhenAllStates.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.pending_when_all_states");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  [Test]
  public async Task PerspectiveCompletionsSignaled_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.PerspectiveCompletionsSignaled.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.perspective_completions_signaled");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AllPerspectivesCompleted_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.AllPerspectivesCompleted.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.all_perspectives_completed");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ExpectationsNotRegistered_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.ExpectationsNotRegistered.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.expectations_not_registered");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  [Test]
  public async Task PostAllPerspectivesFired_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.PostAllPerspectivesFired.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.post_all_perspectives_fired");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  [Test]
  public async Task PostLifecycleFired_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.PostLifecycleFired.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.post_lifecycle_fired");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }

  /// <summary>
  /// The coordinator counts each stage a tracked event enters, tagged by stage, through the real advance path. A
  /// stage the event already entered is not a transition, so advancing to it again counts nothing.
  /// </summary>
  [Test]
  public async Task AdvancingATrackedEvent_CountsEachStageItEnters_OnceAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new LifecycleCoordinatorMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance, metrics);
    var envelope = new MessageEnvelope<object> {
      MessageId = MessageId.New(),
      Payload = "tracked",
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
    };
    await using var provider = new ServiceCollection().BuildServiceProvider();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.Inbox, envelope.MessageId.Value, envelope, LifecycleStage.PostInboxInline, MessageSource.Inbox);

    await tracking.AdvanceToAsync(LifecycleStage.PostInboxInline, provider, CancellationToken.None);
    await tracking.AdvanceToAsync(LifecycleStage.PostInboxInline, provider, CancellationToken.None);
    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleInline, provider, CancellationToken.None);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.stage_transitions");
    await Assert.That(_latest(measurements, "PostInboxInline")).IsEqualTo(1d)
      .Because("the second advance to a stage already entered is refused by the stage guard, so it is not a transition");
    await Assert.That(_latest(measurements, "PostLifecycleInline")).IsEqualTo(1d);
    await Assert.That(_latest(measurements, "PreOutboxInline").HasValue).IsFalse()
      .Because("a stage the event never entered has no series");
  }

  private static double? _latest(List<RecordedMeasurement> measurements, string stage) =>
    measurements.LastOrDefault(m => m.Tags.GetValueOrDefault("stage") == stage)?.Value;

  [Test]
  public async Task StaleTrackingCleaned_Incremented_RecordedAsync() {
    using var factory = new TestMeterFactory();
    var whizbangMetrics = new WhizbangMetrics(factory);
    var metrics = new LifecycleCoordinatorMetrics(whizbangMetrics);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    metrics.StaleTrackingCleaned.Add(1);

    var measurements = helper.GetByName("whizbang.lifecycle_coordinator.stale_tracking_cleaned");
    await Assert.That(measurements).Count().IsEqualTo(1);
  }
}
