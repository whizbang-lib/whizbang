// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Repositories;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>A hand-written service over <see cref="ProbeSaga"/>'s events, under a saga name of the test's own.</summary>
internal sealed class ClosingSagaService(
    string sagaName, ISagaEventEmitter emitter, ISagaItemRepository? itemRepository, BaseSagaModel? projection,
    SagaOptions options, ILogger? logger)
  : BaseSagaService<ProbeSaga.InitiatedEvent, ProbeSaga.ItemsDispatchedEvent, ProbeSaga.ItemStartedEvent,
                    ProbeSaga.ItemCompletedEvent, ProbeSaga.ItemFailedEvent, ProbeSaga.CompletedEvent,
                    ProbeSaga.ResetEvent, ProbeSaga.HookStartedEvent, ProbeSaga.HookCompletedEvent>(
      sagaName, emitter, itemRepository, terminalReader: null, options, logger ?? NullLogger.Instance) {

  private int _projectionLoads;

  public string Name => SagaName;

  public int ProjectionLoads => Volatile.Read(ref _projectionLoads);

  protected override Task<BaseSagaModel?> LoadProjectionAsync(Guid sagaId, CancellationToken cancellationToken) {
    Interlocked.Increment(ref _projectionLoads);
    return Task.FromResult(projection);
  }

  protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count };
  protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, Guid? predecessorSagaId, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count, PredecessorSagaId = predecessorSagaId };
  protected override ProbeSaga.ItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId };
  protected override ProbeSaga.ItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
  protected override ProbeSaga.ItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
  protected override ProbeSaga.ItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, ErrorMessage = errorMessage };
  protected override ProbeSaga.CompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, FinalStatus = finalStatus, CompletedItems = completedItems, FailedItems = failedItems, TotalItems = totalItems };
  protected override ProbeSaga.ResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
  protected override ProbeSaga.HookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName };
  protected override ProbeSaga.HookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) =>
    new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName, Status = status };
}
