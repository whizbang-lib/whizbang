// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Transports;

namespace Whizbang.Core.Workers;

/// <summary>
/// Strategy interface for publishing outbox messages to a transport.
/// Implementations define how messages are published (e.g., to Azure Service Bus, AWS SQS, etc.).
/// This abstraction allows pluggable publish logic in OutboxDrainWorker.
/// </summary>
/// <docs>extending/extensibility/custom-transports</docs>
public interface IMessagePublishStrategy {
  /// <summary>
  /// Checks if the transport is ready to accept messages.
  /// Implementations should check transport connectivity and return false if not ready.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:IMessagePublishStrategy_DefaultIsReadyAsync_ShouldReturnTrueAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:IMessagePublishStrategy_CustomIsReadyAsync_CanBeOverriddenAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:IMessagePublishStrategy_IsReadyAsync_RespectsCancellationTokenAsync</tests>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>True if the transport is ready to accept messages, false otherwise</returns>
  Task<bool> IsReadyAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Publishes a single outbox message to the configured transport.
  /// Called by the publish path of OutboxDrainWorker.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:IMessagePublishStrategy_Interface_ShouldHavePublishAsyncMethodAsync</tests>
  /// <param name="work">The outbox work item containing the message to publish</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Result indicating success/failure and any error details</returns>
  Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken);

  /// <summary>
  /// Whether this strategy supports bulk publishing.
  /// When true, PublishBatchAsync can be called to publish multiple messages in a single transport operation.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:SupportsBulkPublish_WithBulkCapableTransport_ReturnsTrueAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:SupportsBulkPublish_WithoutBulkCapableTransport_ReturnsFalseAsync</tests>
  bool SupportsBulkPublish => false;

  /// <summary>False only for the framework fallback registered when no transport is present. The outbox drain consults
  /// it to leave the rows that need a transport where they are rather than retry a publish that can never succeed; it
  /// still handles what needs none, the rows with no destination: a schedule occurrence is delivered and any other is
  /// completed (#3408). The claim loop consults it too, so an instance with no transport leases only those rows (#3426).</summary>
  bool IsConfigured => true;

  /// <summary>
  /// Publishes a batch of outbox messages to the configured transport.
  /// Groups messages by resolved destination and uses bulk transport when available.
  /// Returns per-message results to enable partial failure handling.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_SingleDestination_CallsTransportOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_MultipleDestinations_GroupsByAddressAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_EventStoreOnlyItems_ReturnSuccessWithoutCallingTransportAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_TransportThrowsForGroup_FailsOnlyThatGroupAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_PerItemRoutingKeys_SetCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_EmptyList_ReturnsEmptyResultsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_PartialItemResults_MapsCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_AllEventStoreOnly_NoTransportCallsAsync</tests>
  /// <param name="workItems">The batch of outbox work items to publish</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Per-message results indicating success or failure</returns>
  Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(
    IReadOnlyList<OutboxWork> workItems,
    CancellationToken cancellationToken
  ) => throw new NotSupportedException("Bulk publish is not supported by this strategy.");
}

/// <summary>
/// Result of a message publish operation.
/// Contains the message ID, success status, completed processing stages, and any error details.
/// </summary>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
public record MessagePublishResult {
  /// <summary>
  /// The message ID that was published (or attempted to publish).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Whether the publish operation succeeded.
  /// True = message was successfully published to transport.
  /// False = publish failed (Error will contain details).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
  public required bool Success { get; init; }

  /// <summary>
  /// The processing status flags that were completed.
  /// For successful publish: MessageProcessingStatus.Published
  /// For partial completion: MessageProcessingStatus.Stored (already stored, publish failed)
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
  public required MessageProcessingStatus CompletedStatus { get; init; }

  /// <summary>
  /// Error message if Success is false. Null if successful.
  /// Contains exception details or transport-specific error information.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
  public string? Error { get; init; }

  /// <summary>The stack trace of the exception behind a failed publish, when the strategy caught one (#3406).</summary>
  /// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:ToFailure_CarriesTheResultAsync</tests>
  public string? StackTrace { get; init; }

  /// <summary>
  /// Classified reason for the failure.
  /// Enables typed filtering and handling of different failure scenarios.
  /// Defaults to Unknown for failures, None for successes.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Success_ShouldHaveCorrectPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:MessagePublishResult_Failure_ShouldHaveErrorMessageAsync</tests>
  public MessageFailureReason Reason { get; init; } = MessageFailureReason.Unknown;

  /// <summary>
  /// <see cref="Error"/>, or <c>publish failed</c> when the strategy reported a failure without
  /// saying why, so a failed message never reaches the failure record or the dead-letter queue
  /// without an error.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:ToFailure_NoError_PublishFailedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:ToFailure_CarriesTheResultAsync</tests>
  internal string ErrorText => Error ?? "publish failed";

  /// <summary>The failure record for a message this result reports as not published.</summary>
  /// <param name="messageId">The outbox message the result is for.</param>
  /// <returns>The failure, carrying this result's status, reason and <see cref="ErrorText"/>.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:ToFailure_CarriesTheResultAsync</tests>
  internal MessageFailure ToFailure(Guid messageId) => new() {
    MessageId = messageId,
    CompletedStatus = CompletedStatus,
    Error = ErrorText,
    Reason = Reason,
    StackTrace = StackTrace,
  };
}

/// <summary>
/// The strategy registered when no transport is present. It reports itself unconfigured, so the
/// outbox drain hands it nothing: after one log line the drain leaves every row that needs a transport
/// where it is and handles only the rows with no destination, delivering a schedule occurrence and
/// completing any other (#3408); and the claim loop leases only those rows (#3426). A
/// publish that reaches it anyway fails with a message naming the cause rather than a
/// NullReferenceException.
/// </summary>
/// <docs>extending/extensibility/custom-transports</docs>
public sealed class NullMessagePublishStrategy : IMessagePublishStrategy, INullDefault {
  private const string NO_TRANSPORT = "No transport is registered, so outbox messages cannot be published.";
  /// <summary>The shared instance; the type carries no state.</summary>
  public static NullMessagePublishStrategy Instance { get; } = new();
  private NullMessagePublishStrategy() { }
  /// <inheritdoc />
  public bool IsConfigured => false;
  /// <inheritdoc />
  public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
  /// <inheritdoc />
  public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken)
    => Task.FromResult(new MessagePublishResult {
      MessageId = work.MessageId,
      Success = false,
      CompletedStatus = MessageProcessingStatus.Failed,
      Error = NO_TRANSPORT
    });
}
