// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052, IDE0060 // RED: stubs until the GREEN commit

using System.Text.Json;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// The changes one Event Grid delivery carries (#3241), read with <see cref="JsonDocument"/> (no serializer, no reflection):
/// a single event or an array of them, in the Event Grid schema or the CloudEvents 1.0 schema. Only the events the source
/// reports become changes: <c>Microsoft.Storage.BlobDeleted</c>, and <c>Microsoft.Storage.BlobRenamed</c> when the account
/// has the hierarchical namespace. Every other event (a <c>BlobCreated</c>, which cannot tell a new blob from an overwrite;
/// a directory or tier event; an event of another account) is passed over.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-event-grid-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridSourceTests.cs</tests>
internal static class AzureBlobEventGridMapping {
  internal const string BLOB_DELETED = "Microsoft.Storage.BlobDeleted";
  internal const string BLOB_RENAMED = "Microsoft.Storage.BlobRenamed";
  private const string STORAGE_ACCOUNTS = "/storageAccounts/";

  /// <summary>The changes <paramref name="body"/> carries, or the reason it is not a storage event delivery.</summary>
  /// <param name="body">The delivery's body.</param>
  /// <param name="account">The source's account; another account's events are passed over.</param>
  /// <param name="renames">Whether renames are reported (the account has the hierarchical namespace).</param>
  /// <param name="error">Why the body is not a delivery, when it is not.</param>
  /// <returns>The changes, or <see langword="null"/> with <paramref name="error"/> set.</returns>
  internal static IReadOnlyList<StorageChange>? Parse(BinaryData body, string account, bool renames, out string? error) =>
    throw new NotImplementedException();
}
