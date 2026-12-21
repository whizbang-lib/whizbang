// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052, IDE0060 // RED: stubs until the GREEN commit

using Azure.Storage.Blobs.ChangeFeed;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes from the Azure Blob change feed (#3241): ordered per blob, durable, and read from a saved position (the
/// change feed's continuation token), so a restart or a takeover misses nothing. Published seconds to minutes after a
/// change, and needs change feed enabled on the account. Reports property, metadata, tag and tier changes and deletes;
/// creates and overwrites only when blob versioning is enabled (<see cref="AzureBlobChangeOptions.BlobVersioning"/>), since
/// the feed tells them apart only by the version an overwrite replaced. It records no renames and no container changes.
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
      | (options.BlobVersioning ? StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated : StorageChangeCapabilities.None);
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
  public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  /// <remarks>Nothing to acknowledge: the saved position is the acknowledgement.</remarks>
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;
}
