// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Sagas;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// Tests for the <see cref="SagaRecoveryReceptorShapes"/> table that drives saga recovery
/// receptor emission. The shapes are a contract with the generated code: a wrong stage or a
/// renamed handler silently changes what every saga emits, so they are pinned here.
/// </summary>
public class SagaRecoveryReceptorShapesTests {
  private const string POST_ALL_PERSPECTIVES_INLINE =
      "global::Whizbang.Core.Messaging.LifecycleStage.PostAllPerspectivesInline";

  [Test]
  public async Task All_ContainsTheSixRecoveryShapesAsync() {
    await Assert.That(SagaRecoveryReceptorShapes.All.Length).IsEqualTo(6);
  }

  /// <summary>
  /// The reclaim handler receives the framework's reclaim trigger at the pre-inbox stage, as the deadline handler does:
  /// the trigger is scheduled and received by the saga's own service (#2695).
  /// </summary>
  [Test]
  public async Task ReclaimDueHandler_UsesTheFrameworkReclaimTrigger_AtThePreInboxStageAsync() {
    var shape = SagaRecoveryReceptorShapes.All.Single(s => s.ClassName == "SagaReclaimDueHandler");

    await Assert.That(shape.SagaEventClassName).IsNull();
    await Assert.That(shape.FrameworkMessageType).IsEqualTo("Whizbang.Sagas.SagaReclaimDueEvent");
    await Assert.That(shape.LifecycleStage).IsEqualTo("global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline");
    await Assert.That(shape.IsCommand).IsFalse();
  }

  /// <summary>
  /// The cancel handler receives the framework's cross-service cancel command at the pre-inbox stage, and is the one
  /// shape that handles a command (#2694); every other shape handles an event.
  /// </summary>
  [Test]
  public async Task CancelHandler_IsACommandHandlerForTheFrameworkCancelAsync() {
    var shape = SagaRecoveryReceptorShapes.All.Single(s => s.ClassName == "SagaCancelHandler");

    await Assert.That(shape.FrameworkMessageType).IsEqualTo("Whizbang.Sagas.CancelSagaCommand");
    await Assert.That(shape.LifecycleStage).IsEqualTo("global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline");
    await Assert.That(SagaRecoveryReceptorShapes.All.Where(s => s.IsCommand).Select(s => s.ClassName)).IsEquivalentTo(["SagaCancelHandler"]);
  }

  /// <summary>
  /// The abandon deadline handler receives the framework's deadline event at the pre-inbox stage, as the tick handler
  /// does: the deadline is scheduled and received by the saga's own service (#2693).
  /// </summary>
  [Test]
  public async Task AbandonDeadlineHandler_UsesTheFrameworkDeadlineType_AtThePreInboxStageAsync() {
    var shape = SagaRecoveryReceptorShapes.All.Single(s => s.ClassName == "SagaAbandonDeadlineHandler");

    await Assert.That(shape.SagaEventClassName).IsNull();
    await Assert.That(shape.FrameworkMessageType).IsEqualTo("Whizbang.Sagas.SagaAbandonDeadlineEvent");
    await Assert.That(shape.LifecycleStage).IsEqualTo("global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline");
  }

  [Test]
  public async Task All_HasDistinctClassNamesAsync() {
    var names = SagaRecoveryReceptorShapes.All.Select(s => s.ClassName).ToList();

    await Assert.That(names.Distinct().Count()).IsEqualTo(names.Count);
  }

  [Test]
  [Arguments("SagaItemCompletedRecoveryHandler", "ItemCompletedEvent")]
  [Arguments("SagaItemFailedRecoveryHandler", "ItemFailedEvent")]
  public async Task PerItemTerminals_FireInlineAfterAllPerspectivesAsync(
      string className, string sagaEventClassName) {
    var shape = SagaRecoveryReceptorShapes.All.Single(s => s.ClassName == className);

    await Assert.That(shape.SagaEventClassName).IsEqualTo(sagaEventClassName);
    await Assert.That(shape.FrameworkMessageType).IsNull();
    await Assert.That(shape.LifecycleStage).IsEqualTo(POST_ALL_PERSPECTIVES_INLINE);
  }

  [Test]
  public async Task WatchdogTickHandler_UsesTheFrameworkTickTypeAsync() {
    var shape = SagaRecoveryReceptorShapes.All
        .Single(s => s.ClassName == "SagaCompletionWatchdogTickHandler");

    await Assert.That(shape.SagaEventClassName).IsNull();
    await Assert.That(shape.FrameworkMessageType)
        .IsEqualTo("Whizbang.Sagas.SagaCompletionWatchdogTickEvent");
  }

  /// <summary>
  /// The tick handler is received at the pre-inbox stage, which runs for every inbox row whichever
  /// service published it; the post-inbox default skipped every tick the saga's own service published.
  /// </summary>
  [Test]
  public async Task WatchdogTickHandler_IsReceivedAtThePreInboxStageAsync() {
    var shape = SagaRecoveryReceptorShapes.All
        .Single(s => s.ClassName == "SagaCompletionWatchdogTickHandler");

    await Assert.That(shape.LifecycleStage).IsEqualTo("global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline");
  }

  [Test]
  public async Task EveryShape_CarriesExactlyOneMessageSourceAsync() {
    foreach (var shape in SagaRecoveryReceptorShapes.All) {
      var hasSagaEvent = shape.SagaEventClassName is not null;
      var hasFrameworkType = shape.FrameworkMessageType is not null;

      await Assert.That(hasSagaEvent != hasFrameworkType).IsTrue();
    }
  }

  [Test]
  public async Task Shape_HasValueEqualityAsync() {
    var a = new SagaRecoveryReceptorShape("H", "E", null, POST_ALL_PERSPECTIVES_INLINE);
    var b = new SagaRecoveryReceptorShape("H", "E", null, POST_ALL_PERSPECTIVES_INLINE);

    await Assert.That(a).IsEqualTo(b);
  }
}
