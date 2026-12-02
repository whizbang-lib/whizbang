// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using SagaClosingTheBooks.Contracts.Sagas;
using SagaClosingTheBooks.Sample.Models;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;
using Whizbang.Sagas;
using Whizbang.Sagas.Helpers;

namespace SagaClosingTheBooks.Sample.Projections;

/// <summary>
/// The run's row. Besides its progress, it applies every way a run ends: completion, a stall, a cancel, an abandonment
/// and the closing of its books. A saga projection that leaves one out is warned about (WHIZ047): its row would keep
/// showing the run as running, and once the run's progress is reclaimed the closing event is all a rebuild sees.
/// </summary>
[PinnedId("38cd57e4-14ef-44d9-8b1e-20db881034f8")]
public class ImportCatalogRunProjection
    : IPerspectiveFor<ImportCatalogRun,
        ImportCatalogSaga.InitiatedEvent,
        ImportCatalogSaga.ItemStartedEvent,
        ImportCatalogSaga.ItemCompletedEvent,
        ImportCatalogSaga.ItemFailedEvent,
        ImportCatalogSaga.CompletedEvent,
        SagaCompletionStalledEvent,
        SagaCanceledEvent,
        SagaAbandonedEvent,
        SagaClosedEvent,
        SagaCommittedEvent,
        SagaRolledBackEvent> {

  /// <summary>The run starts: its identity and how many products it imports.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, ImportCatalogSaga.InitiatedEvent eventData) {
    currentData.RunId = eventData.SagaId;
    currentData.Id = eventData.SagaId;
    currentData.SagaName = eventData.SagaName;
    currentData.EntityId = eventData.EntityId;
    currentData.CreatedAt = eventData.OccurredAt;
    currentData.UpdateTotalItems(eventData.TotalItems, eventData.OccurredAt);
    return currentData;
  }

  /// <summary>A product's import starts, so the run is running.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, ImportCatalogSaga.ItemStartedEvent eventData) {
    currentData.MarkRunningIfPending(eventData.OccurredAt);
    return currentData;
  }

  /// <summary>A product imported.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, ImportCatalogSaga.ItemCompletedEvent eventData) {
    SagaApplyHelper.TrackCompleted(
      currentData, currentData.Items, eventData.SagaId, eventData.SagaName, eventData.ItemIdentifier, eventData.OccurredAt,
      eventData.DisplayName);
    return currentData;
  }

  /// <summary>A product failed; the run goes on.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, ImportCatalogSaga.ItemFailedEvent eventData) {
    SagaApplyHelper.TrackFailed(
      currentData, currentData.Items, eventData.SagaId, eventData.SagaName, eventData.ItemIdentifier, eventData.ErrorMessage,
      eventData.OccurredAt, eventData.ErrorDetails, eventData.DisplayName);
    return currentData;
  }

  /// <summary>Every product reached an end: the run completed, with or without failures.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, ImportCatalogSaga.CompletedEvent eventData) {
    currentData.Status = eventData.FinalStatus;
    currentData.CompletionEventDispatched = true;
    currentData.CompletedAt = eventData.OccurredAt;
    currentData.UpdatedAt = eventData.OccurredAt;
    return currentData;
  }

  /// <summary>
  /// The watchdog gave up waiting: the run is stalled, which is not an ending. An operator may re-drive it until its
  /// abandon timeframe ends it.
  /// </summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaCompletionStalledEvent eventData) {
    SagaApplyHelper.TrackStalled(currentData, eventData.OccurredAt);
    return currentData;
  }

  /// <summary>A caller canceled the run: it is rolled back at once and refuses new work.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaCanceledEvent eventData) {
    SagaApplyHelper.TrackCanceled(currentData, eventData);
    return currentData;
  }

  /// <summary>The run reached its abandon timeframe with no outcome: abandoned and rolled back.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaAbandonedEvent eventData) {
    SagaApplyHelper.TrackAbandoned(currentData, eventData);
    return currentData;
  }

  /// <summary>The run's books closed. This event alone rebuilds the closed row once the run's progress is reclaimed.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaClosedEvent eventData) {
    SagaApplyHelper.TrackClosed(currentData, eventData);
    currentData.RunId = eventData.StreamId;
    return currentData;
  }

  /// <summary>The run's outcome: committed.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaCommittedEvent eventData) {
    SagaApplyHelper.TrackOutcome(currentData, eventData.Outcome, eventData.OccurredAt);
    return currentData;
  }

  /// <summary>The run's outcome: rolled back.</summary>
  public ImportCatalogRun Apply(ImportCatalogRun currentData, SagaRolledBackEvent eventData) {
    SagaApplyHelper.TrackOutcome(currentData, eventData.Outcome, eventData.OccurredAt);
    return currentData;
  }
}
