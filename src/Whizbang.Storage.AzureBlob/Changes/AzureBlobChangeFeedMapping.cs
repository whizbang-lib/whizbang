// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Storage.Blobs.ChangeFeed;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// One change feed record as a provider-neutral change (#3241), or <see langword="null"/> for a record no watch can ask for:
/// a snapshot, a control record, an asynchronous operation or a restore point. A create or an overwrite is reported as a
/// write when the account's blob versioning is not declared, since the feed cannot tell them apart without it.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedSourceTests.cs</tests>
internal static class AzureBlobChangeFeedMapping {
  internal static StorageChange? ToChange(BlobChangeFeedEvent record, string account, bool blobVersioning) {
    var data = record.EventData;
    if (_kind(record, blobVersioning) is not { } kind) {
      return null;
    }
    if (AzureBlobChangeSubjects.Parse(record.Subject, account) is not { } location) {
      return null;
    }
    return new StorageChange {
      Kind = kind,
      Location = location,
      OccurredAt = record.EventTime,
      ProviderEventId = record.Id.ToString(),
      Position = data.Sequencer,
      ETag = data.ETag == default ? null : data.ETag.ToString(),
      VersionId = string.IsNullOrEmpty(data.BlobVersion) ? null : data.BlobVersion,
      Size = kind == StorageChangeKind.ObjectDeleted ? null : data.ContentLength,
      ContentType = string.IsNullOrEmpty(data.ContentType) ? null : data.ContentType,
      PropertyChange = _propertyChange(record),
    };
  }

  // The kind a record reports, or null for one no watch can ask for.
  private static StorageChangeKind? _kind(BlobChangeFeedEvent record, bool blobVersioning) {
    if (record.EventType == BlobChangeFeedEventType.BlobCreated) {
      // Without versioning a create and an overwrite are recorded alike; with it, an overwrite names the version it replaced.
      if (!blobVersioning) {
        return StorageChangeKind.ObjectWritten;
      }
      return string.IsNullOrEmpty(record.EventData.PreviousInfo?.OldBlobVersion) ? StorageChangeKind.ObjectCreated : StorageChangeKind.ObjectContentUpdated;
    }
    if (record.EventType == BlobChangeFeedEventType.BlobDeleted) {
      return StorageChangeKind.ObjectDeleted;
    }
    return record.EventType == BlobChangeFeedEventType.BlobPropertiesUpdated || record.EventType == BlobChangeFeedEventType.BlobTierChanged
      ? StorageChangeKind.ObjectPropertiesChanged
      : null;
  }

  // What a property change changed: the tier for a tier change, the metadata or the tags by the operation, else properties.
  private static StoragePropertyChange _propertyChange(BlobChangeFeedEvent record) {
    if (record.EventType == BlobChangeFeedEventType.BlobTierChanged) {
      return StoragePropertyChange.AccessTier;
    }
    if (record.EventData.BlobOperationName == BlobOperationName.SetBlobMetadata) {
      return StoragePropertyChange.Metadata;
    }
    return record.EventData.BlobOperationName == BlobOperationName.SetBlobTags ? StoragePropertyChange.Tags : StoragePropertyChange.Properties;
  }
}

/// <summary>
/// The blob a storage event's subject names (#3241): <c>/blobServices/default/containers/{container}/blobs/{path}</c>, as the
/// change feed and Event Grid both write it.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-events-each-source-reports</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeSubjectsTests.cs</tests>
internal static class AzureBlobChangeSubjects {
  private const string CONTAINERS = "/containers/";
  private const string BLOBS = "/blobs/";

  /// <summary>The location of the blob <paramref name="subject"/> names in <paramref name="account"/>, or <see langword="null"/>.</summary>
  internal static StorageObjectLocation? Parse(string? subject, string account) {
    if (subject is null) {
      return null;
    }
    var containerAt = subject.IndexOf(CONTAINERS, StringComparison.Ordinal);
    if (containerAt < 0) {
      return null;
    }
    var blobsAt = subject.IndexOf(BLOBS, containerAt + CONTAINERS.Length, StringComparison.Ordinal);
    if (blobsAt < 0) {
      return null;
    }
    var container = subject[(containerAt + CONTAINERS.Length)..blobsAt];
    var path = subject[(blobsAt + BLOBS.Length)..];
    return container.Length == 0 || path.Length == 0
      ? null
      : new StorageObjectLocation(AzureBlobArchiveObjectStore.PROVIDER_NAME, account, container, path);
  }

  /// <summary>
  /// The location a blob or Data Lake URL names (<c>https://{account}.blob.core.windows.net/{container}/{path}</c>, or the
  /// <c>dfs</c> endpoint), decoded, or <see langword="null"/>.
  /// </summary>
  internal static StorageObjectLocation? FromUrl(string? url, string account) {
    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) {
      return null;
    }
    var segments = uri.AbsolutePath.TrimStart('/');
    var slash = segments.IndexOf('/', StringComparison.Ordinal);
    if (slash <= 0 || slash == segments.Length - 1) {
      return null;
    }
    return new StorageObjectLocation(AzureBlobArchiveObjectStore.PROVIDER_NAME, account,
      Uri.UnescapeDataString(segments[..slash]), Uri.UnescapeDataString(segments[(slash + 1)..]));
  }
}
