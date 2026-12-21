// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052, IDE0060 // RED: stubs until the GREEN commit

using Azure.Storage.Blobs.ChangeFeed;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// One change feed record as a provider-neutral change (#3241), or <see langword="null"/> for a record no watch can ask for:
/// a snapshot, a control record, an asynchronous operation, a restore point, and a create or overwrite when the account's
/// blob versioning is not declared (the feed cannot tell them apart without it).
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedSourceTests.cs</tests>
internal static class AzureBlobChangeFeedMapping {
  internal static StorageChange? ToChange(BlobChangeFeedEvent record, string account, bool blobVersioning) => throw new NotImplementedException();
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
  internal static StorageObjectLocation? Parse(string? subject, string account) => throw new NotImplementedException();

  /// <summary>
  /// The location a blob or Data Lake URL names (<c>https://{account}.blob.core.windows.net/{container}/{path}</c>, or the
  /// <c>dfs</c> endpoint), decoded, or <see langword="null"/>.
  /// </summary>
  internal static StorageObjectLocation? FromUrl(string? url, string account) => throw new NotImplementedException();
}
