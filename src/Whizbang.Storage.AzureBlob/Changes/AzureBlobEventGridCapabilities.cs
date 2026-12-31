// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>What Event Grid can report of an account (#3241), the same whether it delivers to a queue or posts to the service.</summary>
/// <docs>fundamentals/storage/azure-blob-change-events#choosing-a-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridSourceTests.cs</tests>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridWebhookSourceTests.cs</tests>
internal static class AzureBlobEventGridCapabilities {
  /// <summary>What Event Grid reports of the account <paramref name="options"/> describes.</summary>
  /// <param name="options">The account's facts.</param>
  /// <returns>The capabilities.</returns>
  internal static StorageChangeCapabilities For(AzureBlobChangeOptions options) =>
    StorageChangeCapabilities.ObjectWritten | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push
    | (options.HierarchicalNamespace ? StorageChangeCapabilities.ObjectRenamed : StorageChangeCapabilities.None);

  /// <summary>How to get what Event Grid does not report.</summary>
  /// <param name="missing">The capabilities a watch asked for.</param>
  /// <returns>The advice.</returns>
  internal static string DescribeFix(StorageChangeCapabilities missing) {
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
}
