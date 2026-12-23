// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes pushed by Event Grid (#3241), delivered to a Service Bus queue and read from it with the Azure Service
/// Bus transport's client: low latency, but unordered and not replayable (a delivery is completed once its changes are
/// dispatched, and Service Bus redelivers one that is not). Event Grid's <c>BlobCreated</c> cannot tell a new blob from an
/// overwrite and Event Grid publishes no metadata, property or tag changes, so this source reports writes, deletes, and
/// renames on an account with the hierarchical namespace (<see cref="AzureBlobChangeOptions.HierarchicalNamespace"/>). A delivery that
/// is not a storage event is dead-lettered with the reason.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-event-grid-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridSourceTests.cs</tests>
public sealed partial class AzureBlobEventGridSource : IStorageChangeSource {
  /// <summary>The dead-letter reason of a delivery that is not a storage event.</summary>
  public const string NOT_A_STORAGE_EVENT = "NotAStorageEvent";

  private readonly ServiceBusReceiver _receiver;
  private readonly AzureBlobChangeOptions _options;
  private readonly ILogger _logger;

  /// <summary>Creates the source over <paramref name="receiver"/>, the queue the Event Grid subscription delivers to.</summary>
  /// <param name="receiver">The queue's receiver, in peek-lock mode.</param>
  /// <param name="account">The storage account's name; another account's events are passed over.</param>
  /// <param name="options">The account's facts and the source's settings.</param>
  /// <param name="logger">Logs each delivery dead-lettered.</param>
  public AzureBlobEventGridSource(ServiceBusReceiver receiver, string account, AzureBlobChangeOptions options, ILogger<AzureBlobEventGridSource>? logger = null) {
    ArgumentNullException.ThrowIfNull(receiver);
    ArgumentException.ThrowIfNullOrWhiteSpace(account);
    ArgumentNullException.ThrowIfNull(options);
    _receiver = receiver;
    _options = options;
    _logger = logger ?? NullLogger<AzureBlobEventGridSource>.Instance;
    Account = account;
    Name = $"{AzureBlobArchiveObjectStore.PROVIDER_NAME}:{account}:event-grid:{receiver.EntityPath}";
    Capabilities = StorageChangeCapabilities.ObjectWritten | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push
      | (options.HierarchicalNamespace ? StorageChangeCapabilities.ObjectRenamed : StorageChangeCapabilities.None);
  }

  /// <inheritdoc />
  public string Name { get; }

  /// <inheritdoc />
  public string Provider => AzureBlobArchiveObjectStore.PROVIDER_NAME;

  /// <inheritdoc />
  public string Account { get; }

  /// <inheritdoc />
  public StorageChangeCapabilities Capabilities { get; }

  /// <inheritdoc />
  public string DescribeFix(StorageChangeCapabilities missing) {
    const string useTheChangeFeed = AzureBlobStorageOptions.CHANGES_SECTION + ":Source to ChangeFeed";
    var fixes = new List<string>();
    if ((missing & (StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated)) != 0) {
      fixes.Add("Event Grid's BlobCreated cannot tell a new blob from an overwrite; set " + useTheChangeFeed
        + ", with blob versioning enabled on the account and " + AzureBlobStorageOptions.CHANGES_SECTION + ":BlobVersioning set to true. "
        + "Or watch ObjectWritten, which reports every write without telling them apart.");
    }
    if ((missing & StorageChangeCapabilities.ObjectPropertiesChanged) != 0) {
      fixes.Add("Event Grid publishes no metadata, property or tag changes; set " + useTheChangeFeed + ".");
    }
    if ((missing & StorageChangeCapabilities.ObjectRenamed) != 0) {
      fixes.Add("Event Grid reports renames only on an account with the hierarchical namespace: enable it and set "
        + AzureBlobStorageOptions.CHANGES_SECTION + ":HierarchicalNamespace to true.");
    }
    if ((missing & (StorageChangeCapabilities.ContainerCreated | StorageChangeCapabilities.ContainerDeleted)) != 0) {
      fixes.Add("No Azure Blob source reports container changes; remove ContainerCreated and ContainerDeleted from the watch.");
    }
    if ((missing & (StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable)) != 0) {
      fixes.Add("Event Grid delivers unordered and keeps no history; set " + useTheChangeFeed + ", which is ordered per blob and replayable.");
    }
    return string.Join(" ", fixes);
  }

  /// <inheritdoc />
  /// <remarks>
  /// Waits up to <see cref="AzureBlobChangeOptions.ReceiveWaitTime"/> for a delivery. A delivery that is not a storage event is
  /// dead-lettered at once; every other one is held (peek-locked) until <see cref="AcknowledgeAsync"/> completes it.
  /// </remarks>
  public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
    var received = await _receiver.ReceiveMessagesAsync(maxChanges, _options.ReceiveWaitTime, cancellationToken).ConfigureAwait(false);
    var changes = new List<StorageChange>();
    var held = new List<ServiceBusReceivedMessage>(received.Count);
    foreach (var message in received) {
      if (AzureBlobEventGridMapping.Parse(message.Body, Account, _options.HierarchicalNamespace, out var error) is { } parsed) {
        changes.AddRange(parsed);
        held.Add(message);
        continue;
      }
      LogDeadLettered(_logger, message.MessageId, _receiver.EntityPath, error!);
      await _receiver.DeadLetterMessageAsync(message, NOT_A_STORAGE_EVENT, error, cancellationToken).ConfigureAwait(false);
    }
    return new StorageChangeBatch(changes, null) { Receipt = held };
  }

  /// <inheritdoc />
  /// <remarks>Completes the batch's deliveries, so Service Bus does not deliver them again.</remarks>
  public async Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(batch);
    if (batch.Receipt is not IReadOnlyList<ServiceBusReceivedMessage> held) {
      return;
    }
    foreach (var message in held) {
      await _receiver.CompleteMessageAsync(message, cancellationToken).ConfigureAwait(false);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Storage changes: delivery {MessageId} on queue {Queue} is not an Event Grid storage event and was dead-lettered: {Reason}")]
  static partial void LogDeadLettered(ILogger logger, string messageId, string queue, string reason);
}
