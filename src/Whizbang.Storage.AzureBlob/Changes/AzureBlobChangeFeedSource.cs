// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Storage.Blobs.ChangeFeed;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes from the Azure Blob change feed (#3241): ordered per blob, durable, and read from a saved position (the
/// change feed's continuation token), so a restart or a takeover misses nothing. Published seconds to minutes after a
/// change, and needs change feed enabled on the account. Reports property, metadata, tag and tier changes and deletes;
/// creates and overwrites when blob versioning is enabled (<see cref="AzureBlobChangeOptions.BlobVersioning"/>), since the feed
/// tells them apart only by the version an overwrite replaced, and otherwise both as writes. It records no renames and no container changes.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedSourceTests.cs</tests>
public sealed class AzureBlobChangeFeedSource : IStorageChangeSource {
  private readonly BlobChangeFeedClient _client;
  private readonly AzureBlobChangeOptions _options;
  private readonly TimeProvider _time;

  /// <summary>Creates the source over <paramref name="client"/>, the change feed of <paramref name="account"/>.</summary>
  /// <param name="client">The account's change feed client.</param>
  /// <param name="account">The storage account's name.</param>
  /// <param name="options">The account's facts and the source's settings.</param>
  /// <param name="timeProvider">The clock <see cref="AzureBlobChangeFeedStart.Now"/> reads; the system clock when <see langword="null"/>.</param>
  public AzureBlobChangeFeedSource(BlobChangeFeedClient client, string account, AzureBlobChangeOptions options, TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(client);
    ArgumentException.ThrowIfNullOrWhiteSpace(account);
    ArgumentNullException.ThrowIfNull(options);
    _client = client;
    _options = options;
    _time = timeProvider ?? TimeProvider.System;
    Account = account;
    Name = $"{AzureBlobArchiveObjectStore.PROVIDER_NAME}:{account}:change-feed";
    Capabilities = StorageChangeCapabilities.ObjectPropertiesChanged | StorageChangeCapabilities.ObjectDeleted
      | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable
      | (options.BlobVersioning ? StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated : StorageChangeCapabilities.ObjectWritten);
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
    var fixes = new List<string>();
    if ((missing & (StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated)) != 0) {
      fixes.Add("Enable blob versioning on the storage account and set " + AzureBlobStorageOptions.CHANGES_SECTION
        + ":BlobVersioning to true: the change feed tells a new blob from an overwrite only by the version an overwrite replaced. Or "
        + "watch ObjectWritten, which reports every write without telling them apart.");
    }
    if ((missing & StorageChangeCapabilities.ObjectRenamed) != 0) {
      fixes.Add("The change feed records no renames; on an account with the hierarchical namespace, set " + AzureBlobStorageOptions.CHANGES_SECTION
        + ":Source to EventGrid, which reports them.");
    }
    if ((missing & (StorageChangeCapabilities.ContainerCreated | StorageChangeCapabilities.ContainerDeleted)) != 0) {
      fixes.Add("No Azure Blob source reports container changes; remove ContainerCreated and ContainerDeleted from the watch.");
    }
    if ((missing & StorageChangeCapabilities.Push) != 0) {
      fixes.Add("The change feed is published seconds to minutes after a change; set " + AzureBlobStorageOptions.CHANGES_SECTION
        + ":Source to EventGrid for changes pushed as they happen.");
    }
    return string.Join(" ", fixes);
  }

  /// <inheritdoc />
  public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
    // One page of the feed: the SDK fills it up to the size asked for, and its token is the position after it.
    var pages = _changes(cursor).AsPages(cursor, maxChanges).GetAsyncEnumerator(cancellationToken);
    await using (pages.ConfigureAwait(false)) {
      if (!await pages.MoveNextAsync().ConfigureAwait(false)) {
        return StorageChangeBatch.Empty(cursor);
      }
      var page = pages.Current;
      List<StorageChange> changes = [.. page.Values.Select(e => AzureBlobChangeFeedMapping.ToChange(e, Account, _options.BlobVersioning)).OfType<StorageChange>()];
      return new StorageChangeBatch(changes, page.ContinuationToken ?? cursor);
    }
  }

  // The feed from the saved position; with none, from now or from the beginning, as configured.
  private Azure.AsyncPageable<BlobChangeFeedEvent> _changes(string? cursor) {
    if (cursor is not null) {
      return _client.GetChangesAsync(cursor);
    }
    return _options.StartFrom == AzureBlobChangeFeedStart.Beginning ? _client.GetChangesAsync() : _client.GetChangesAsync(_time.GetUtcNow(), null);
  }

  /// <inheritdoc />
  /// <remarks>Nothing to acknowledge: the saved position is the acknowledgement.</remarks>
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;
}
