// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Tags;
using Whizbang.Core.Validation;
using Whizbang.Core.Workers;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Stores held storage change messages through the ledger's save (#3241), as a work coordinator strategy stores an ordinary
/// publish's: with the time-ordering check, coalescing and audit records. Each event this service handles itself is also
/// saved as a message of its own inbox, under the event's id, so it is handled from there, once: the copy that may come back
/// from a transport is the same message, which the inbox takes once.
/// </summary>
/// <remarks>
/// The distribute stages do not run: nothing of the service runs before the save, and nothing after it may fail a batch that
/// is saved.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#handlers-run-from-the-inbox</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeSaveStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangeHandlingTests.cs</tests>
internal sealed class StorageChangeOutbox(IServiceScopeFactory scopes, IStorageChangeLedger ledger) {
  private const string SITE = "StorageChanges.Save";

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
    var queues = _queue(save.Messages, services);
    OutboxMessage[] messages = [.. queues.OutboxMessages, .. queues.PendingAuditMessages];
    InboxMessage[] handledHere = [.. queues.OutboxMessages.Select(m => _toOwnInbox(m, services)).OfType<InboxMessage>()];
    var partitionCount = WorkCoordinatorFlushHelper.ResolvePartitionCount(services, services.GetRequiredService<WorkCoordinatorOptions>());
    var result = await ledger.SaveAsync(
      save with { Messages = messages, InboxMessages = handledHere, PartitionCount = partitionCount },
      async token => {
        var coordinator = services.GetRequiredService<IWorkCoordinator>();
        await coordinator.StoreOutboxMessagesAsync(messages, partitionCount, token).ConfigureAwait(false);
        await coordinator.StoreInboxMessagesAsync(handledHere, partitionCount, token).ConfigureAwait(false);
      }, cancellationToken).ConfigureAwait(false);
    if (result.Outcome == StorageChangeSaveOutcome.Saved) {
      // Claimed on this tick rather than on the next poll, as after any store.
      services.GetService<IWorkChannelWriter>()?.SignalNewWorkAvailable();
      services.GetService<IInboxChannelWriter>()?.SignalNewInboxWorkAvailable();
    }
    return result;
  }

  // The messages as a strategy queues them: checked, coalesced, and with their audit records when auditing is on.
  private static WorkCoordinatorQueues _queue(IReadOnlyList<OutboxMessage> messages, IServiceProvider services) {
    var queues = new WorkCoordinatorQueues(services.GetRequiredService<ILogger<StorageChangeOutbox>>(),
      services.GetService<IAuditDecisionHook>(), services.GetService<CoalesceGroupResolver>(), services.GetService<AuditTypeResolver>());
    var guidOrdering = services.GetService<GuidOrderingValidator>() ?? GuidOrderingValidator.Default;
    var systemEvents = services.GetOptionsValue<SystemEventOptions>();
    foreach (var message in messages) {
      StreamIdGuard.ThrowIfNonNullEmpty(message.StreamId, message.MessageId, SITE, message.MessageType);
      guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, SITE);
      queues.AddOutboxMessage(message, systemEvents);
    }
    return queues;
  }

  // The inbox message this service handles the event from, or null when it handles none of that type, or handled it while
  // it was published. Deferred to its delivery, as a scheduled publish's own handling is (#1401), so the service handles a
  // message it sent itself; completed only once handled, so a failure is retried and a stop loses nothing.
  private static InboxMessage? _toOwnInbox(OutboxMessage message, IServiceProvider services) {
    var envelope = (MessageEnvelope<JsonElement>)message.Envelope;
    if (!message.IsEvent || (envelope.DispatchContext.Mode & Dispatch.DispatchModes.LocalDispatch) != 0
        || services.GetService<IConsumerRegistry>()?.HasAnyConsumer(message.MessageType) == false) {
      return null;
    }
    var own = envelope.UnderContext(envelope.DispatchContext with { LocalDeferred = true, CompletesAfterHandling = true });
    return ReceivedInboxMessageBuilder.Build(
      new ReceivedInboxMessageBuilder.ReceivedEnvelope(own, own, message.EnvelopeType, message.MessageType, IsEvent: true),
      ReceivedInboxMessageBuilder.Classify(services, own, message.MessageType), SITE,
      services.GetService<IEventMarkerResolver>(), services.GetService<IEphemeralModeResolver>());
  }
}
