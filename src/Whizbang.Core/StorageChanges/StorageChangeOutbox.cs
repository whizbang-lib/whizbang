// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Tags;
using Whizbang.Core.Tracing;
using Whizbang.Core.Validation;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Flushes held storage change messages the way a work coordinator strategy flushes an ordinary publish (the time-ordering
/// check, coalescing, audit records, the distribute stages, the wake of the outbox), with one difference: the store is the
/// ledger's save, so the messages commit with the changes' provider ids and the source's position (#3241).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeSaveStepTests.cs</tests>
internal sealed class StorageChangeOutbox(IServiceScopeFactory scopes, IStorageChangeLedger ledger) {
  private const string STRATEGY = "storage-changes";

  /// <summary>Saves <paramref name="save"/> with its messages, as they are stored, or nothing of it.</summary>
  /// <param name="save">The save, with the messages held.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the ledger did.</returns>
  public async Task<StorageChangeSaveResult> SaveAsync(StorageChangeSave save, CancellationToken cancellationToken) {
    // Nothing held: only a position to move, or a service with no outbox, whose events were handled in process.
    if (save.Messages.Count == 0) {
      return await ledger.SaveAsync(save, static _ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
    }
    await using var scope = scopes.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<StorageChangeOutbox>>();
    var queues = _queue(save.Messages, services, logger);
    var result = StorageChangeSaveResult.Saved;
    try {
      _ = await WorkCoordinatorFlushHelper.ExecuteFlushAsync(new FlushContext(
        Coordinator: null, scopes,
        services.GetRequiredService<IServiceInstanceProvider>(), services.GetRequiredService<WorkCoordinatorOptions>(),
        [.. queues.OutboxMessages], [], [], [], [], [],
        services.GetService<ILifecycleMessageDeserializer>(), logger, services.GetService<IOptionsMonitor<TracingOptions>>(),
        services.GetService<LifecycleMetrics>(), services.GetService<IWorkChannelWriter>(), [.. queues.PendingAuditMessages],
        Metrics: services.GetService<WorkCoordinatorMetrics>(), Strategy: STRATEGY, DetachedWork: services.GetService<DetachedLifecycleWork>(),
        Store: async (coordinator, messages, partitionCount, ct) => {
          result = await ledger.SaveAsync(
            save with { Messages = messages, PartitionCount = partitionCount },
            token => coordinator.StoreOutboxMessagesAsync(messages, partitionCount, token), ct).ConfigureAwait(false);
          if (result.Outcome != StorageChangeSaveOutcome.Saved) {
            // Nothing was stored, so the flush ends here: its later stages are for messages that were.
            throw new OperationCanceledException("The storage changes were not saved: " + result.Outcome);
          }
        }), cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) when (result.Outcome != StorageChangeSaveOutcome.Saved) {
      // Withdrawn above; the caller learns why from the result.
    }
    return result;
  }

  // The messages as a strategy queues them: checked, coalesced, and with their audit records when auditing is on.
  private static WorkCoordinatorQueues _queue(IReadOnlyList<OutboxMessage> messages, IServiceProvider services, ILogger logger) {
    var queues = new WorkCoordinatorQueues(
      logger, services.GetService<IAuditDecisionHook>(), services.GetService<CoalesceGroupResolver>(), services.GetService<AuditTypeResolver>());
    var guidOrdering = services.GetService<GuidOrderingValidator>() ?? GuidOrderingValidator.Default;
    var systemEvents = services.GetOptionsValue<SystemEventOptions>();
    foreach (var message in messages) {
      StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, "StorageChanges.QueueOutbox", message.MessageType);
      guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, "StorageChanges.QueueOutbox");
      queues.AddOutboxMessage(message, systemEvents);
    }
    return queues;
  }
}
