// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Configuration;

namespace Whizbang.Storage.AzureBlob;

/// <summary>Which Azure source reports the account's storage changes (#3241), as <c>Whizbang:Storage:AzureBlob:Changes:Source</c> names it.</summary>
/// <docs>fundamentals/storage/azure-blob-change-events#choosing-a-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeConfigurationTests.cs</tests>
public enum AzureBlobChangeSource {
  /// <summary>No source: the account's changes are not reported, whatever is watched. For a service that watches another source.</summary>
  None = 0,

  /// <summary>
  /// The blob change feed: ordered per blob, durable and replayable from a saved position. A change is reported only once its
  /// hour is over and published, which can be more than an hour after it was made. Needs change feed enabled on the account.
  /// </summary>
  ChangeFeed = 1,

  /// <summary>
  /// Event Grid, delivered to a Service Bus queue: pushed with low latency, unordered, not replayable, and unable to tell a
  /// new blob from an overwrite, so it reports both as a write.
  /// </summary>
  EventGrid = 2,

  /// <summary>
  /// Event Grid, posted straight to an HTTPS endpoint of the service (<c>MapWhizbangStorageChanges</c> in
  /// <c>Whizbang.Hosting.AspNet</c>), with no queue between: reports what <see cref="EventGrid"/> does, and needs
  /// <see cref="AzureBlobChangeOptions.Webhook"/> to say who may post.
  /// </summary>
  EventGridWebhook = 3,
}

/// <summary>Where the change feed source starts when no position was saved for it (#3241).</summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeFeedSourceTests.cs</tests>
public enum AzureBlobChangeFeedStart {
  /// <summary>
  /// When the source first reads: the time is saved, and every change made after it is dispatched. The change feed is kept in
  /// hourly segments of approximate time, so changes made up to about two and a quarter hours before it may be dispatched too.
  /// </summary>
  Now = 0,

  /// <summary>At the oldest change the account still keeps.</summary>
  Beginning = 1,
}

/// <summary>
/// Storage change events from Azure Blob Storage (#3241), bound from <c>Whizbang:Storage:AzureBlob:Changes</c>: which source
/// reports them, the facts about the account each source's capabilities depend on, and the source's own settings. The
/// account is the shared one (<c>Whizbang:Storage:AzureBlob</c>) unless this section names its own.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#configuration</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobChangeConfigurationTests.cs</tests>
public sealed class AzureBlobChangeOptions {
  /// <summary>
  /// The source (<c>Source</c>: <c>ChangeFeed</c>, the default, <c>EventGrid</c>, <c>EventGridWebhook</c> or <c>None</c>). It is
  /// read once a watch is configured (<c>Whizbang:StorageChanges:Watches</c>), and not before.
  /// </summary>
  public AzureBlobChangeSource Source { get; set; } = AzureBlobChangeSource.ChangeFeed;

  /// <summary>This feature's own Blob service endpoint (<c>ServiceUri</c>); the shared account's when unset.</summary>
  public Uri? ServiceUri { get; set; }

  /// <summary>This feature's own connection string (<c>ConnectionString</c>); the shared account's when unset.</summary>
  public SensitiveString? ConnectionString { get; set; }

  /// <summary>
  /// Whether blob versioning is enabled on the account (<c>BlobVersioning</c>, default false). The change feed tells a new
  /// blob from an overwrite only by the version an overwrite replaced, so the change feed source reports
  /// <c>ObjectCreated</c> and <c>ObjectContentUpdated</c> when this is true, and <c>ObjectWritten</c> for both when it is not.
  /// </summary>
  public bool BlobVersioning { get; set; }

  /// <summary>
  /// Whether the account has the hierarchical namespace (Data Lake Storage) enabled (<c>HierarchicalNamespace</c>, default
  /// false). Event Grid reports renames only on such an account, so the Event Grid source reports <c>ObjectRenamed</c> only
  /// when this is true.
  /// </summary>
  public bool HierarchicalNamespace { get; set; }

  /// <summary>Where the change feed source starts when no position is saved (<c>StartFrom</c>, default <c>Now</c>).</summary>
  public AzureBlobChangeFeedStart StartFrom { get; set; }

  /// <summary>
  /// The Service Bus queue the Event Grid subscription delivers to (<c>QueueName</c>); required for the Event Grid source,
  /// which reads it with the Azure Service Bus transport's client.
  /// </summary>
  public string? QueueName { get; set; }

  /// <summary>
  /// How long one read of the Event Grid queue waits for a delivery before it returns empty (<c>ReceiveWaitTime</c>,
  /// default 30 seconds). The read waits for the change itself, so a pushed change is dispatched as it arrives.
  /// </summary>
  public TimeSpan ReceiveWaitTime { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>Who may post to the webhook source (<c>Webhook</c>); required for it, unused by the others.</summary>
  public AzureBlobWebhookOptions Webhook { get; set; } = new();

  /// <summary>The key that named this feature's own account, or <see langword="null"/>.</summary>
  internal string? AccountSource { get; set; }

  /// <summary>Why these settings cannot run, or <see langword="null"/>.</summary>
  /// <returns>The refusal.</returns>
  internal string? Refusal() {
    if (Source == AzureBlobChangeSource.EventGrid && string.IsNullOrWhiteSpace(QueueName)) {
      return $"{AzureBlobStorageOptions.CHANGES_SECTION}:{nameof(Source)} is {nameof(AzureBlobChangeSource.EventGrid)}, and "
        + $"{AzureBlobStorageOptions.CHANGES_SECTION}:{nameof(QueueName)} is not set. Name the Service Bus queue the Event Grid "
        + "subscription delivers the account's blob events to.";
    }
    if (Source == AzureBlobChangeSource.EventGridWebhook && Webhook.Refusal() is { } webhook) {
      return webhook;
    }
    return ReceiveWaitTime <= TimeSpan.Zero
      ? $"{AzureBlobStorageOptions.CHANGES_SECTION}:{nameof(ReceiveWaitTime)} is '{ReceiveWaitTime}', which is not a positive time span."
      : null;
  }
}
