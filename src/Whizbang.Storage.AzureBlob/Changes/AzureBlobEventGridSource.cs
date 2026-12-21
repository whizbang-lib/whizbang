// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052, IDE0060 // RED: stubs until the GREEN commit

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes pushed by Event Grid (#3241), delivered to a Service Bus queue and read from it with the Azure Service
/// Bus transport's client: low latency, but unordered and not replayable (a delivery is completed once its changes are
/// dispatched, and Service Bus redelivers one that is not). Event Grid's <c>BlobCreated</c> cannot tell a new blob from an
/// overwrite and Event Grid publishes no metadata, property or tag changes, so this source reports deletes, and renames on
/// an account with the hierarchical namespace (<see cref="AzureBlobChangeOptions.HierarchicalNamespace"/>). A delivery that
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
    Capabilities = StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push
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
  public string DescribeFix(StorageChangeCapabilities missing) => throw new NotImplementedException();

  /// <inheritdoc />
  /// <remarks>
  /// Waits up to <see cref="AzureBlobChangeOptions.ReceiveWaitTime"/> for a delivery. A delivery that is not a storage event is
  /// dead-lettered at once; every other one is held (peek-locked) until <see cref="AcknowledgeAsync"/> completes it.
  /// </remarks>
  public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  /// <remarks>Completes the batch's deliveries, so Service Bus does not deliver them again.</remarks>
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => throw new NotImplementedException();

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Storage changes: delivery {MessageId} on queue {Queue} is not an Event Grid storage event and was dead-lettered: {Reason}")]
  static partial void LogDeadLettered(ILogger logger, string messageId, string queue, string reason);
}
