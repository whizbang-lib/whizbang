// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Tests.Generated;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>A saga run's row, projected in the same project that declares the saga (#2745).</summary>
public class SameProjectSagaRun : BaseSagaModel {
  /// <summary>
  /// The run's stream: the saga id every event of the run is stored on. Named here rather than read from
  /// <see cref="BaseSagaModel.Id"/>, as a model written before that was the stream id does (#2746).
  /// </summary>
  [StreamId(Override = true)]
  public Guid RunId { get; set; }
}

/// <summary>
/// A perspective over the events <see cref="GeneratorTestDefaultSaga"/>'s <c>[Saga]</c> declaration generates, compiled
/// in the same project as the declaration. Before #2745 this project did not build: the perspective generator cannot see
/// the saga generator's output and reported WHIZ030 for every event.
/// </summary>
[PinnedId("a3f0c1e2-6b7d-4e58-9c21-0d4f7a9b2e63")]
public class SameProjectSagaRunProjection
    : IPerspectiveFor<SameProjectSagaRun,
        GeneratorTestDefaultSaga.InitiatedEvent,
        GeneratorTestDefaultSaga.CompletedEvent,
        SagaCanceledEvent,
        SagaAbandonedEvent,
        SagaClosedEvent> {

  /// <summary>The run starts.</summary>
  public SameProjectSagaRun Apply(SameProjectSagaRun currentData, GeneratorTestDefaultSaga.InitiatedEvent eventData) {
    currentData.RunId = eventData.SagaId;
    currentData.SagaName = eventData.SagaName;
    currentData.TotalItems = eventData.TotalItems;
    return currentData;
  }

  /// <summary>The run completes.</summary>
  public SameProjectSagaRun Apply(SameProjectSagaRun currentData, GeneratorTestDefaultSaga.CompletedEvent eventData) {
    currentData.Status = eventData.FinalStatus;
    return currentData;
  }

  /// <summary>A caller canceled the run.</summary>
  public SameProjectSagaRun Apply(SameProjectSagaRun currentData, SagaCanceledEvent eventData) {
    SagaApplyHelper.TrackCanceled(currentData, eventData);
    return currentData;
  }

  /// <summary>The run reached its abandon timeframe with no outcome.</summary>
  public SameProjectSagaRun Apply(SameProjectSagaRun currentData, SagaAbandonedEvent eventData) {
    SagaApplyHelper.TrackAbandoned(currentData, eventData);
    return currentData;
  }

  /// <summary>The run's books closed.</summary>
  public SameProjectSagaRun Apply(SameProjectSagaRun currentData, SagaClosedEvent eventData) {
    SagaApplyHelper.TrackClosed(currentData, eventData);
    return currentData;
  }
}

/// <summary>
/// End-to-end proof for #2745: this project declares a <c>[Saga]</c> and a perspective over its generated events, and
/// loads both generators, exactly as a single-project consumer does. That it compiles at all is the first assertion;
/// these check that what the perspective generator produced for the events it could not see is what a separate-project
/// build produces.
/// </summary>
/// <docs>fundamentals/sagas/whizbang-sagas</docs>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaPerspectiveSameProjectTests {

  private const string SERVICE = "same-project-service";

  [Test]
  public async Task GeneratedSagaEvents_AreAssociatedWithThePerspectiveUnderTheirRuntimeNamesAsync() {
    var associations = PerspectiveRegistrationExtensions.GetMessageAssociations(SERVICE);

    var messageTypes = associations.Select(a => a.MessageType).ToArray();
    await Assert.That(messageTypes).Contains(TypeNameFormatter.Format(typeof(GeneratorTestDefaultSaga.InitiatedEvent)))
      .Because("an event is routed to its perspectives by the runtime name it is stored under; any other spelling is "
             + "an association no stored event ever matches");
    await Assert.That(messageTypes).Contains(TypeNameFormatter.Format(typeof(GeneratorTestDefaultSaga.CompletedEvent)));
  }

  [Test]
  public async Task GeneratedSagaEvent_IsAppliedThroughTheGeneratedAssociationAsync() {
    var sagaId = Guid.NewGuid();
    var initiated = new GeneratorTestDefaultSaga.InitiatedEvent { SagaId = sagaId, TotalItems = 3 };

    var associations = PerspectiveRegistrationExtensions
      .GetPerspectiveAssociations<SameProjectSagaRun, GeneratorTestDefaultSaga.InitiatedEvent>(SERVICE);

    await Assert.That(associations).Count().IsEqualTo(1);
    var applied = associations[0].ApplyDelegate(new SameProjectSagaRun(), initiated);
    await Assert.That(applied.RunId).IsEqualTo(sagaId);
    await Assert.That(applied.TotalItems).IsEqualTo(3);
    await Assert.That(applied.SagaName).IsEqualTo(GeneratorTestDefaultSaga.SagaName);
  }
}
