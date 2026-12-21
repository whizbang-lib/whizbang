// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;
using Whizbang.Testing.Contracts;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the Event Grid source over recorded deliveries on its Service Bus queue. It reads the Event Grid and the
/// CloudEvents schemas; reports deletes, and renames on an account with the hierarchical namespace; passes over a
/// BlobCreated (which cannot tell a new blob from an overwrite) and another account's events; dead-letters a delivery
/// that is not a storage event; completes what it delivered once it is acknowledged; and says how to get what it lacks.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobEventGridSource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobEventGridMapping.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-event-grid-source</docs>
public class AzureBlobEventGridSourceTests {
  private const string ACCOUNT = AzureChangeFixtures.ACCOUNT;
  private const string QUEUE = "blob-events";

  internal static RecordedQueueReceiver RecordedQueue() => new(QUEUE,
    AzureChangeFixtures.Delivery(AzureChangeFixtures.EventGrid("blob-deleted.eventgrid.json"), "m1"),
    AzureChangeFixtures.Delivery(AzureChangeFixtures.EventGrid("blob-deleted.cloudevents.json"), "m2"),
    AzureChangeFixtures.Delivery(AzureChangeFixtures.EventGrid("blob-renamed.eventgrid.json"), "m3"),
    AzureChangeFixtures.Delivery(AzureChangeFixtures.EventGrid("blob-created.eventgrid.json"), "m4"));

  /// <summary>What the recorded deliveries are, on an account with the hierarchical namespace.</summary>
  internal static List<StorageChange> ExpectedWithHierarchicalNamespace() => [
    new() {
      Kind = StorageChangeKind.ObjectDeleted,
      Location = new StorageObjectLocation("azure-blob", ACCOUNT, "uploads", "invoices/2026/a.pdf"),
      OccurredAt = DateTimeOffset.Parse("2026-12-20T09:30:00.1234567Z", System.Globalization.CultureInfo.InvariantCulture),
      ProviderEventId = "831e1650-001e-001b-66ab-eeb76e069631",
      Position = "0000000000000281000000000002F5CA",
      ContentType = "application/pdf",
    },
    new() {
      Kind = StorageChangeKind.ObjectDeleted,
      Location = new StorageObjectLocation("azure-blob", ACCOUNT, "uploads", "invoices/2026/b.pdf"),
      OccurredAt = DateTimeOffset.Parse("2026-12-20T09:31:00Z", System.Globalization.CultureInfo.InvariantCulture),
      ProviderEventId = "9aeb0fdf-c01e-0131-0922-9eb549000000",
      Position = "0000000000000281000000000002F5CB",
      ContentType = "text/plain",
    },
    new() {
      Kind = StorageChangeKind.ObjectRenamed,
      Location = new StorageObjectLocation("azure-blob", ACCOUNT, "uploads", "archive/a b.pdf"),
      PreviousLocation = new StorageObjectLocation("azure-blob", ACCOUNT, "uploads", "inbox/a b.pdf"),
      OccurredAt = DateTimeOffset.Parse("2026-12-20T09:32:00Z", System.Globalization.CultureInfo.InvariantCulture),
      ProviderEventId = "6f6a5a8c-801f-0044-1e9f-0b6b0d000000",
      Position = "00000000000004420000000000028963",
    },
  ];

  private static AzureBlobEventGridSource _source(RecordedQueueReceiver queue, bool hierarchicalNamespace = true) =>
    new(queue, ACCOUNT, new AzureBlobChangeOptions {
      Source = AzureBlobChangeSource.EventGrid,
      QueueName = QUEUE,
      HierarchicalNamespace = hierarchicalNamespace,
      ReceiveWaitTime = TimeSpan.FromSeconds(5),
    });

  [Test]
  public async Task Read_ReportsDeletesAndRenames_InBothSchemas_AndPassesOverACreateAsync() {
    var queue = RecordedQueue();
    var source = _source(queue);

    var batch = await source.ReadAsync(null, 10, default);
    var lockedBeforeAck = queue.Locked.Count;
    await source.AcknowledgeAsync(batch, default);

    await Assert.That(batch.Changes).IsEquivalentTo(ExpectedWithHierarchicalNamespace(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(batch.Cursor).IsNull();
    await Assert.That(queue.Receives.Single()).IsEqualTo((10, (TimeSpan?)TimeSpan.FromSeconds(5)))
      .Because("a read waits for a delivery up to the configured wait, so a pushed change is dispatched as it arrives");
    await Assert.That(lockedBeforeAck).IsEqualTo(4).Because("deliveries are held until their changes are dispatched");
    await Assert.That(queue.Completed.Select(m => m.MessageId)).IsEquivalentTo(["m1", "m2", "m3", "m4"])
      .Because("a passed-over create is completed too, or it would be delivered again forever");
    await Assert.That(source.Name).IsEqualTo("azure-blob:acct1:event-grid:blob-events");
    await Assert.That(source.Capabilities).IsEqualTo(
      StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.ObjectRenamed | StorageChangeCapabilities.Push);
  }

  [Test]
  public async Task WithoutTheHierarchicalNamespace_ARenameIsNotReported_AndNotDeclaredAsync() {
    var source = _source(RecordedQueue(), hierarchicalNamespace: false);

    var batch = await source.ReadAsync(null, 10, default);

    await Assert.That(batch.Changes.Select(c => c.Kind)).IsEquivalentTo([StorageChangeKind.ObjectDeleted, StorageChangeKind.ObjectDeleted]);
    await Assert.That(source.Capabilities).IsEqualTo(StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push);
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectRenamed)).Contains("HierarchicalNamespace to true");
  }

  [Test]
  public async Task ADeliveryNotAcknowledged_IsDeliveredAgainOnceItsLockExpires_WithTheSameIdAsync() {
    var queue = RecordedQueue();
    var source = _source(queue);

    var first = await source.ReadAsync(null, 1, default);
    queue.ExpireLocks();
    var again = await source.ReadAsync(null, 1, default);

    await Assert.That(again.Changes.Single().ProviderEventId).IsEqualTo(first.Changes.Single().ProviderEventId)
      .Because("the reader's deduplication relies on a redelivery carrying the same provider id");
  }

  [Test]
  [Arguments("not json at all", "not JSON")]
  [Arguments("{\"hello\":\"world\"}", "needs a type, an id, a time and a topic")]
  [Arguments("[{\"eventType\":\"Microsoft.Storage.BlobDeleted\",\"id\":\"x\",\"eventTime\":\"not a time\",\"topic\":\"/storageAccounts/acct1\"}]", "needs a type")]
  [Arguments("42", "needs a type")]
  public async Task ADeliveryThatIsNotAStorageEvent_IsDeadLetteredWithTheReasonAsync(string body, string reason) {
    var queue = new RecordedQueueReceiver(QUEUE, AzureChangeFixtures.Delivery(BinaryData.FromString(body), "bad"));
    var source = _source(queue);

    var batch = await source.ReadAsync(null, 10, default);
    await source.AcknowledgeAsync(batch, default);

    await Assert.That(batch.Changes.Count).IsEqualTo(0);
    await Assert.That(queue.DeadLettered.Single().Reason).IsEqualTo(AzureBlobEventGridSource.NOT_A_STORAGE_EVENT);
    await Assert.That(queue.DeadLettered.Single().Description).Contains(reason);
    await Assert.That(queue.Completed.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AnArrayOfEvents_AnotherAccountsEvent_AndADeleteOfNoBlob_AreReadAsDeliveredAsync() {
    const string other = "{\"topic\":\"/subscriptions/s/resourceGroups/g/providers/Microsoft.Storage/storageAccounts/otheraccount\","
      + "\"subject\":\"/blobServices/default/containers/c/blobs/x\",\"eventType\":\"Microsoft.Storage.BlobDeleted\",\"id\":\"o1\","
      + "\"eventTime\":\"2026-12-20T09:00:00Z\",\"data\":{\"sequencer\":\"1\"}}";
    const string noBlob = "{\"topic\":\"/subscriptions/s/resourceGroups/g/providers/Microsoft.Storage/storageAccounts/acct1/x\","
      + "\"subject\":\"/blobServices/default/containers/c\",\"eventType\":\"Microsoft.Storage.BlobDeleted\",\"id\":\"n1\","
      + "\"eventTime\":\"2026-12-20T09:00:00Z\"}";
    const string noAccount = "{\"topic\":\"/subscriptions/s\",\"subject\":\"/blobServices/default/containers/c/blobs/x\","
      + "\"eventType\":\"Microsoft.Storage.BlobDeleted\",\"id\":\"n2\",\"eventTime\":\"2026-12-20T09:00:00Z\"}";
    const string badRename = "{\"topic\":\"/providers/Microsoft.Storage/storageAccounts/acct1\",\"subject\":\"/blobServices/default/containers/c/blobs/x\","
      + "\"eventType\":\"Microsoft.Storage.BlobRenamed\",\"id\":\"r1\",\"eventTime\":\"2026-12-20T09:00:00Z\","
      + "\"data\":{\"destinationUrl\":\"https://acct1.dfs.core.windows.net/c\",\"sourceUrl\":\"not a url\"}}";
    const string badSource = "{\"topic\":\"/providers/Microsoft.Storage/storageAccounts/acct1\",\"subject\":\"/blobServices/default/containers/c/blobs/x\","
      + "\"eventType\":\"Microsoft.Storage.BlobRenamed\",\"id\":\"r2\",\"eventTime\":\"2026-12-20T09:00:00Z\","
      + "\"data\":{\"destinationUrl\":\"https://acct1.dfs.core.windows.net/c/x\",\"sourceUrl\":\"not a url\"}}";
    var deleted = AzureChangeFixtures.EventGrid("blob-deleted.eventgrid.json").ToString();
    var queue = new RecordedQueueReceiver(QUEUE,
      AzureChangeFixtures.Delivery(BinaryData.FromString("[" + deleted + "," + other + "," + noBlob + "," + noAccount + "," + badRename + "," + badSource + "]"), "batch"));
    var source = _source(queue);

    var batch = await source.ReadAsync(null, 10, default);

    await Assert.That(batch.Changes.Select(c => c.ProviderEventId)).IsEquivalentTo(["831e1650-001e-001b-66ab-eeb76e069631"])
      .Because("another account's event, a delete that names no blob and a rename whose ends cannot be read are passed over");
    await Assert.That(queue.DeadLettered.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AcknowledgingABatchWithNothingHeld_DoesNothingAsync() {
    var queue = RecordedQueue();
    var source = _source(queue);

    await source.AcknowledgeAsync(StorageChangeBatch.Empty(null), default);

    await Assert.That(queue.Completed.Count).IsEqualTo(0);
    await Assert.That(async () => await source.AcknowledgeAsync(null!, default)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DescribeFix_SaysHowToGetEachMissingCapabilityAsync() {
    var source = _source(RecordedQueue());

    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectCreated)).Contains("cannot tell a new blob from an overwrite");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectPropertiesChanged)).Contains("no metadata, property or tag changes");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ContainerDeleted)).Contains("No Azure Blob source reports container changes");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.Ordered)).Contains("unordered and keeps no history");
  }

  [Test]
  public async Task Constructor_RefusesAMissingPartAsync() {
    var options = new AzureBlobChangeOptions();

    await Assert.That(() => new AzureBlobEventGridSource(null!, ACCOUNT, options)).Throws<ArgumentNullException>();
    await Assert.That(() => new AzureBlobEventGridSource(RecordedQueue(), "", options)).Throws<ArgumentException>();
    await Assert.That(() => new AzureBlobEventGridSource(RecordedQueue(), ACCOUNT, null!)).Throws<ArgumentNullException>();
  }
}

/// <summary>#3241: the Event Grid source, on an account with the hierarchical namespace, passes the provider contract.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class AzureBlobEventGridSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() =>
    Task.FromResult(new StorageChangeSourceScenario(
      new AzureBlobEventGridSource(AzureBlobEventGridSourceTests.RecordedQueue(), AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions {
        Source = AzureBlobChangeSource.EventGrid,
        QueueName = "blob-events",
        HierarchicalNamespace = true,
      }),
      AzureBlobEventGridSourceTests.ExpectedWithHierarchicalNamespace()));
}
