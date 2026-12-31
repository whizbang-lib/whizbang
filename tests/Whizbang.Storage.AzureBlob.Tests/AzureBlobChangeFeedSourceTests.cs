// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.Contracts;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the change feed source over recorded change feed records. With blob versioning it tells a create from an
/// overwrite by the version an overwrite replaced; it reports metadata, tag, property and tier changes and deletes; it
/// passes over snapshots; it resumes from the continuation token it returned; with no saved position it starts now or
/// at the beginning; and it says how to get what it lacks.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeFeedSource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeFeedMapping.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
public class AzureBlobChangeFeedSourceTests {
  private const string ACCOUNT = AzureChangeFixtures.ACCOUNT;

  internal static readonly StorageObjectLocation Invoice = new("azure-blob", ACCOUNT, "uploads", "invoices/2026/a.pdf");

  /// <summary>What the recorded records are, with blob versioning declared, as the source must report them.</summary>
  internal static List<StorageChange> ExpectedWithVersioning() => [
    _change(StorageChangeKind.ObjectCreated, "2026-12-20T09:00:00Z", "62616073-8020-0000-00ff-233467060cc0",
      "00000000000000010000000000000002000000000000001d", "0x8D9F7F7D3E4F2C1", "2026-12-20T09:00:00.0000000Z", 2048, "application/pdf"),
    _change(StorageChangeKind.ObjectContentUpdated, "2026-12-20T09:05:00Z", "62616073-8020-0000-00ff-233467060cc1",
      "00000000000000010000000000000002000000000000001e", "0x8D9F7F7D3E4F2C2", "2026-12-20T09:05:00.0000000Z", 4096, "application/pdf"),
    _change(StorageChangeKind.ObjectPropertiesChanged, "2026-12-20T09:06:00Z", "62616073-8020-0000-00ff-233467060cc2",
      "00000000000000010000000000000002000000000000001f", "0x8D9F7F7D3E4F2C3", "2026-12-20T09:06:00.0000000Z", 4096, "application/pdf")
      with { PropertyChange = StoragePropertyChange.Metadata },
    _change(StorageChangeKind.ObjectPropertiesChanged, "2026-12-20T09:07:00Z", "62616073-8020-0000-00ff-233467060cc3",
      "000000000000000100000000000000020000000000000020", "0x8D9F7F7D3E4F2C3", null, 4096, "application/pdf")
      with { PropertyChange = StoragePropertyChange.Tags },
    _change(StorageChangeKind.ObjectPropertiesChanged, "2026-12-20T09:07:30Z", "62616073-8020-0000-00ff-233467060cc7",
      "000000000000000100000000000000020000000000000021", "0x8D9F7F7D3E4F2C5", null, 4096, "application/x-pdf"),
    _change(StorageChangeKind.ObjectPropertiesChanged, "2026-12-20T09:08:00Z", "62616073-8020-0000-00ff-233467060cc4",
      "000000000000000100000000000000020000000000000022", "0x8D9F7F7D3E4F2C3", null, 4096, "application/pdf")
      with { PropertyChange = StoragePropertyChange.AccessTier },
    _change(StorageChangeKind.ObjectDeleted, "2026-12-20T09:10:00Z", "62616073-8020-0000-00ff-233467060cc6",
      "000000000000000100000000000000020000000000000024", "0x8D9F7F7D3E4F2C3", null, null, "application/pdf"),
  ];

  /// <summary>The same records without blob versioning: the create and the overwrite are both a write.</summary>
  internal static List<StorageChange> ExpectedWithoutVersioning() => [.. ExpectedWithVersioning().Select(static c =>
    c.Kind is StorageChangeKind.ObjectCreated or StorageChangeKind.ObjectContentUpdated ? c with { Kind = StorageChangeKind.ObjectWritten } : c)];

  private static StorageChange _change(StorageChangeKind kind, string at, string id, string sequencer, string etag, string? version, long? size,
      string contentType) => new() {
        Kind = kind,
        Location = Invoice,
        OccurredAt = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture),
        ProviderEventId = id,
        Position = sequencer,
        ETag = etag,
        VersionId = version,
        Size = size,
        ContentType = contentType,
      };

  private static AzureBlobChangeFeedSource _source(Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedClient client, bool versioning = true,
      AzureBlobChangeFeedStart start = AzureBlobChangeFeedStart.Beginning, TimeProvider? time = null) =>
    new(client, ACCOUNT, new AzureBlobChangeOptions { Source = AzureBlobChangeSource.ChangeFeed, BlobVersioning = versioning, StartFrom = start }, time);

  [Test]
  public async Task WithVersioning_EveryRecordBecomesItsChange_AndSnapshotsArePassedOverAsync() {
    var source = _source(new RecordedChangeFeedClient(AzureChangeFixtures.ChangeFeedRecords()));

    var batch = await source.ReadAsync(null, 100, default);

    await Assert.That(batch.Changes).IsEquivalentTo(ExpectedWithVersioning(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(batch.Cursor).IsEqualTo("8").Because("the position is after every record read, the passed-over ones included");
    await Assert.That(source.Name).IsEqualTo("azure-blob:acct1:change-feed");
    await Assert.That(source.Provider).IsEqualTo("azure-blob");
    await Assert.That(source.Capabilities).IsEqualTo(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated
      | StorageChangeCapabilities.ObjectPropertiesChanged | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered
      | StorageChangeCapabilities.Replayable);
  }

  [Test]
  public async Task WithoutVersioning_CreatesAndOverwritesAreReportedAsWrites_AndDeclaredSoAsync() {
    var source = _source(new RecordedChangeFeedClient(AzureChangeFixtures.ChangeFeedRecords()), versioning: false);

    var batch = await source.ReadAsync(null, 100, default);

    await Assert.That(batch.Changes).IsEquivalentTo(ExpectedWithoutVersioning(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the feed cannot tell a new blob from an overwrite, so it reports the write and no more");
    await Assert.That(source.Capabilities).IsEqualTo(StorageChangeCapabilities.ObjectWritten | StorageChangeCapabilities.ObjectPropertiesChanged
      | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable);
    var fix = source.DescribeFix(StorageChangeCapabilities.ObjectCreated);
    await Assert.That(fix).Contains("Enable blob versioning");
    await Assert.That(fix).Contains("watch ObjectWritten").Because("a watch that needs no distinction has a fix that needs no change to the account");
  }

  [Test]
  public async Task Reading_ResumesFromTheTokenItReturned_AndStartsNowOrAtTheBeginningAsync() {
    var records = AzureChangeFixtures.ChangeFeedRecords();
    var client = new RecordedChangeFeedClient(records);
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 10, 22, 0, TimeSpan.Zero));

    var first = await _source(client).ReadAsync(null, 2, default);
    var next = await _source(client).ReadAsync(first.Cursor, 2, default);
    var now = _source(client, start: AzureBlobChangeFeedStart.Now, time: time);
    var start = await now.ReadAsync(null, 100, default);
    var fromNow = await now.ReadAsync(start.Cursor, 100, default);

    await Assert.That(first.Changes.Select(c => c.Kind)).IsEquivalentTo([StorageChangeKind.ObjectCreated, StorageChangeKind.ObjectContentUpdated]);
    await Assert.That(next.Changes.Select(c => c.PropertyChange)).IsEquivalentTo([StoragePropertyChange.Metadata, StoragePropertyChange.Tags]);
    await Assert.That(fromNow.Changes[0].ProviderEventId).IsEqualTo("62616073-8020-0000-00ff-233467060cc3")
      .Because("starting now skips the segments that can hold nothing made after the start");
    await Assert.That(client.Calls).IsEquivalentTo(["beginning", "continue 2", "from 2026-12-20T09:07:00.0000000+00:00"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AFeedWithNoPage_LeavesThePositionWhereItWasAsync() {
    var source = _source(new EmptyFeed());

    var batch = await source.ReadAsync("7", 10, default);

    await Assert.That(batch.Changes.Count).IsEqualTo(0);
    await Assert.That(batch.Cursor).IsEqualTo("7");
    await source.AcknowledgeAsync(batch, default);
  }

  [Test]
  public async Task ARecordWhoseSubjectNamesNoBlob_IsPassedOverAsync() {
    var record = AzureChangeFixtures.ChangeFeedRecords()[^1];
    var odd = Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedModelFactory.BlobChangeFeedEvent(
      record.Topic, "/blobServices/default/containers/uploads", record.EventType, record.EventTime, record.Id, record.EventData, 5, "1");

    await Assert.That(AzureBlobChangeFeedMapping.ToChange(odd, ACCOUNT, blobVersioning: true)).IsNull();
  }

  [Test]
  public async Task ACreateThatNamesNoPreviousVersion_IsANewBlobAsync() {
    var record = AzureChangeFixtures.ChangeFeedRecords()[0];
    var data = record.EventData;
    var bare = Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedModelFactory.BlobChangeFeedEvent(
      record.Topic, record.Subject, record.EventType, record.EventTime, record.Id,
      Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedModelFactory.BlobChangeFeedEventData(
        "PutBlob", data.ClientRequestId, data.RequestId, data.ETag, data.ContentType, data.ContentLength, data.BlobType, data.BlobVersion,
        data.ContainerVersion, data.BlobAccessTier, 0, null, null, null, false, data.Sequencer, null, null, null, null, null),
      5, "1");

    await Assert.That(AzureBlobChangeFeedMapping.ToChange(bare, ACCOUNT, blobVersioning: true)!.Kind).IsEqualTo(StorageChangeKind.ObjectCreated)
      .Because("a record with no previous information replaced no version");
  }

  [Test]
  public async Task ARecordWithNoETagOrContentType_ReportsNeitherAsync() {
    var record = AzureChangeFixtures.ChangeFeedRecords()[2];
    var data = record.EventData;
    var bare = Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedModelFactory.BlobChangeFeedEvent(
      record.Topic, record.Subject, record.EventType, record.EventTime, record.Id,
      Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedModelFactory.BlobChangeFeedEventData(
        "SetBlobMetadata", data.ClientRequestId, data.RequestId, default, null, data.ContentLength, data.BlobType, null,
        data.ContainerVersion, null, 0, null, null, null, false, data.Sequencer, null, null, null, null, null),
      5, "1");

    var change = AzureBlobChangeFeedMapping.ToChange(bare, ACCOUNT, blobVersioning: false)!;

    await Assert.That(change.ETag).IsNull();
    await Assert.That(change.ContentType).IsNull();
    await Assert.That(change.VersionId).IsNull();
    await Assert.That(change.PropertyChange).IsEqualTo(StoragePropertyChange.Metadata);
  }

  [Test]
  public async Task APageWithNoContinuationToken_KeepsThePositionItWasReadAtAsync() {
    var record = AzureChangeFixtures.ChangeFeedRecords()[^1];
    var source = _source(new UntokenedFeed(record));

    var batch = await source.ReadAsync("4", 10, default);

    await Assert.That(batch.Changes.Single().Kind).IsEqualTo(StorageChangeKind.ObjectDeleted);
    await Assert.That(batch.Cursor).IsEqualTo("4");
  }

  // A feed whose one page carries no continuation token, whatever position it is read from.
  private sealed class UntokenedFeed(Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent record) : Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedClient {
    public override Azure.AsyncPageable<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent> GetChangesAsync(string continuationToken) => new OnePage(record);
  }

  private sealed class OnePage(Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent record) : Azure.AsyncPageable<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent> {
    public override async IAsyncEnumerable<Azure.Page<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent>> AsPages(
        string? continuationToken = null, int? pageSizeHint = null) {
      RecordedChangeFeedClient.RefuseContinuation(continuationToken);
      await Task.CompletedTask;
      yield return Azure.Page<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent>.FromValues([record], null, new NoResponse());
    }
  }

  [Test]
  public async Task DescribeFix_SaysHowToGetEachMissingCapabilityAsync() {
    var source = _source(new RecordedChangeFeedClient([]));

    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectRenamed)).Contains("EventGrid");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ContainerCreated)).Contains("No Azure Blob source reports container changes");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.Push)).Contains("more than an hour after it was made").And.Contains(":Source to EventGrid");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectRenamed | StorageChangeCapabilities.Push).Split(". ").Length)
      .IsGreaterThan(1).Because("each missing capability gets its own fix");
  }

  [Test]
  public async Task Constructor_RefusesAMissingPartAsync() {
    var options = new AzureBlobChangeOptions();
    var client = new RecordedChangeFeedClient([]);

    await Assert.That(() => new AzureBlobChangeFeedSource(null!, ACCOUNT, options)).Throws<ArgumentNullException>();
    await Assert.That(() => new AzureBlobChangeFeedSource(client, " ", options)).Throws<ArgumentException>();
    await Assert.That(() => new AzureBlobChangeFeedSource(client, ACCOUNT, null!)).Throws<ArgumentNullException>();
  }

  private sealed class EmptyFeed : Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedClient {
    public override Azure.AsyncPageable<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent> GetChangesAsync(string continuationToken) =>
      Azure.AsyncPageable<Azure.Storage.Blobs.ChangeFeed.BlobChangeFeedEvent>.FromPages([]);
  }
}

/// <summary>#3241: the change feed source, with blob versioning, passes the provider contract over the recorded records.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class AzureBlobChangeFeedSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() =>
    Task.FromResult(new StorageChangeSourceScenario(
      new AzureBlobChangeFeedSource(new RecordedChangeFeedClient(AzureChangeFixtures.ChangeFeedRecords()), AzureChangeFixtures.ACCOUNT,
        new AzureBlobChangeOptions { Source = AzureBlobChangeSource.ChangeFeed, BlobVersioning = true, StartFrom = AzureBlobChangeFeedStart.Beginning }),
      AzureBlobChangeFeedSourceTests.ExpectedWithVersioning()));
}

/// <summary>#3241: the change feed source without blob versioning passes the provider contract too, reporting writes.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class AzureBlobUnversionedChangeFeedSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() =>
    Task.FromResult(new StorageChangeSourceScenario(
      new AzureBlobChangeFeedSource(new RecordedChangeFeedClient(AzureChangeFixtures.ChangeFeedRecords()), AzureChangeFixtures.ACCOUNT,
        new AzureBlobChangeOptions { Source = AzureBlobChangeSource.ChangeFeed, StartFrom = AzureBlobChangeFeedStart.Beginning }),
      AzureBlobChangeFeedSourceTests.ExpectedWithoutVersioning()));
}
