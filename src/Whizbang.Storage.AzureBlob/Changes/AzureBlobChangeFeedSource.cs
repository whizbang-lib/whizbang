// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Azure.Storage.Blobs.ChangeFeed;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes from the Azure Blob change feed (#3241): ordered per blob, durable, and read from a saved position (the
/// change feed's continuation token), so a restart or a takeover misses nothing. Late: the feed is kept in hourly segments,
/// and the SDK reads only those the account has completed, so a change is reported only once its hour is over and
/// published, which can be more than an hour after it was made. Needs change feed enabled on the account. Reports property,
/// metadata, tag and tier changes and deletes;
/// creates and overwrites when blob versioning is enabled (<see cref="AzureBlobChangeOptions.BlobVersioning"/>), since the feed
/// tells them apart only by the version an overwrite replaced, and otherwise both as writes. It records no renames and no container changes.
/// </summary>
/// <remarks>
/// With <see cref="AzureBlobChangeFeedStart.Now"/> and no saved position, the first read returns the time itself as the
/// position, before the feed is read. Until its hour is published the feed returns no page, and so no continuation token; a
/// start taken from the clock at every read would stay ahead of the feed, and nothing would ever be reported.
/// </remarks>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedSourceTests.cs</tests>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedStartTests.cs</tests>
public sealed class AzureBlobChangeFeedSource : IStorageChangeSource {
  /// <summary>What a position that is a start time begins with; the SDK's continuation token is a JSON object, so it begins with a brace.</summary>
  private const string START = "whizbang-start:";

  /// <summary>
  /// How long after a segment's time a change it holds can have been made: the segment's hour, and the 15 minutes Microsoft
  /// gives as the bound of its approximate time. The feed is read from this much before the start, so no change made after
  /// the start is in a segment passed over.
  /// </summary>
  private static readonly TimeSpan _segmentReach = TimeSpan.FromMinutes(75);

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
      fixes.Add("The change feed reports a change only once its hour is over and published, which can be more than an hour after it was made; set "
        + AzureBlobStorageOptions.CHANGES_SECTION + ":Source to EventGrid for changes pushed as they happen.");
    }
    return string.Join(" ", fixes);
  }

  /// <inheritdoc />
  public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
    if (cursor is null && _options.StartFrom == AzureBlobChangeFeedStart.Now) {
      // Saved before the feed is read, so neither a feed with nothing published yet nor one that fails moves the start.
      return StorageChangeBatch.Empty(START + _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
    }
    // One page of the feed: the SDK fills it up to the size asked for, and its token is the position after it.
    // The position goes to GetChangesAsync: the SDK's AsPages refuses a continuation token.
    var pages = _changes(cursor).AsPages(pageSizeHint: maxChanges).GetAsyncEnumerator(cancellationToken);
    await using (pages.ConfigureAwait(false)) {
      if (!await pages.MoveNextAsync().ConfigureAwait(false)) {
        return StorageChangeBatch.Empty(cursor);
      }
      var page = pages.Current;
      List<StorageChange> changes = [.. page.Values.Select(e => AzureBlobChangeFeedMapping.ToChange(e, Account, _options.BlobVersioning)).OfType<StorageChange>()];
      return new StorageChangeBatch(changes, page.ContinuationToken ?? cursor);
    }
  }

  // The feed from the saved position, a continuation token or a start time; with none, from the beginning.
  private Azure.AsyncPageable<BlobChangeFeedEvent> _changes(string? cursor) {
    if (cursor is null) {
      return _client.GetChangesAsync();
    }
    return cursor.StartsWith(START, StringComparison.Ordinal) ? _client.GetChangesAsync(_start(cursor) - _segmentReach, null) : _client.GetChangesAsync(cursor);
  }

  private DateTimeOffset _start(string position) =>
    DateTimeOffset.TryParseExact(position.AsSpan(START.Length), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
      ? start
      : throw new InvalidOperationException(
        $"The saved position of the storage change source {Name} is '{position}', a start time that cannot be read. Delete the source's row "
        + "from wh_storage_change_cursors to start it again, from now or from the beginning as configured.");

  /// <inheritdoc />
  /// <remarks>Nothing to acknowledge: the saved position is the acknowledgement.</remarks>
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;
}
