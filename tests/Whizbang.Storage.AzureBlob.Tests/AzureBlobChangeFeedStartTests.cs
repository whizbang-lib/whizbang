// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Azure;
using Azure.Storage.Blobs.ChangeFeed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: a change feed first read "from now" starts at a time that is saved, not at each poll's own now. The SDK reads only
/// the hours the feed has completed, so the first polls find nothing and get no continuation token; a start that moved with
/// the clock would stay ahead of the feed for ever, and no change would ever be delivered.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeFeedSource.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
public class AzureBlobChangeFeedStartTests {
  private const string SOURCE = "azure-blob:acct1:change-feed";

  private static DateTimeOffset _at(int hour, int minute = 0) => new(2026, 12, 20, hour, minute, 0, TimeSpan.Zero);

  /// <summary>One service: its saved positions outlive the instances that poll.</summary>
  private sealed class Service(DateTimeOffset now) {
    public FakeTimeProvider Time { get; } = new(now);
    public HourlyChangeFeed Feed { get; } = new();
    public IStorageChangeLedger Ledger { get; init; } = new InMemoryStorageChangeLedger();
    public Published Events { get; } = new();

    /// <summary>The names of the changes delivered, in order.</summary>
    public IEnumerable<string> Delivered => Events.Ids.Select(Feed.NameOf);

    public StorageChangePoller Instance() {
      var options = new StorageChangeOptions();
      options.Watches["all"] = new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectCreated };
      var source = new AzureBlobChangeFeedSource(Feed, AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions { BlobVersioning = true }, Time);
      return new StorageChangePoller([source], Options.Create(options), new StorageChangeSaveServices(Ledger, Events, new NoScopes()), Time, null);
    }

    public async Task<StorageChangePoll> PollAtAsync(StorageChangePoller instance, DateTimeOffset now) {
      Time.SetUtcNow(now);
      return await instance.PollAsync(SOURCE, default);
    }
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AChange_InAnHourTheFeedPublishesLater_IsDeliveredAsync(bool restarted) {
    var service = new Service(_at(10, 20));
    service.Feed.Record(segment: _at(8), at: _at(8, 30), "before");
    service.Feed.LastConsumable = _at(8);
    var instance = service.Instance();

    var first = await service.PollAtAsync(instance, _at(10, 20));
    service.Feed.Record(segment: _at(10), at: _at(10, 40), "after");
    service.Feed.LastConsumable = _at(10);
    var later = await service.PollAtAsync(restarted ? service.Instance() : instance, _at(12, 5));
    var again = await service.PollAtAsync(instance, _at(12, 6));

    await Assert.That(first.Outcome).IsEqualTo(StorageChangePollOutcome.CaughtUp).Because("the poll ends: a start with nothing after it is not read in a loop");
    await Assert.That(first.Changes).IsEqualTo(0);
    await Assert.That(later.Dispatched).IsEqualTo(1);
    await Assert.That(service.Delivered).IsEquivalentTo(["after"]);
    await Assert.That(again).IsEqualTo(new StorageChangePoll(SOURCE, StorageChangePollOutcome.CaughtUp, 1, 0, 0));
  }

  [Test]
  public async Task AChange_AfterQuietHoursTheFeedHasNoSegmentFor_IsDeliveredAsync() {
    var service = new Service(_at(10, 20));
    var instance = service.Instance();

    // Neither a segment nor a last published hour: an account whose feed has recorded nothing yet.
    var quiet = new List<StorageChangePoll>();
    foreach (var hour in (int[])[10, 11, 12, 13, 14]) {
      quiet.Add(await service.PollAtAsync(instance, _at(hour, 20)));
    }
    service.Feed.Record(segment: _at(14), at: _at(14, 50), "at last");
    service.Feed.LastConsumable = _at(14);
    _ = await service.PollAtAsync(instance, _at(16, 20));

    await Assert.That(quiet.Select(static p => p.Outcome).Distinct()).IsEquivalentTo([StorageChangePollOutcome.CaughtUp]);
    await Assert.That(quiet.Skip(1).Select(static p => p.Batches).Distinct()).IsEquivalentTo([1]).Because("the start is saved once, by the first poll");
    await Assert.That(service.Delivered).IsEquivalentTo(["at last"]);
  }

  [Test]
  public async Task TwoInstances_StartingAtOnce_StartFromOneTime_AndDeliverTheChangeOnceAsync() {
    var service = new Service(_at(10, 20)) { Ledger = new MeetingLedger(new InMemoryStorageChangeLedger(), readers: 2) };
    var (one, other) = (service.Instance(), service.Instance());

    var first = await Task.WhenAll(one.PollAsync(SOURCE, default), _laterAsync());
    service.Feed.Record(segment: _at(10), at: _at(10, 40), "after");
    service.Feed.LastConsumable = _at(10);
    _ = await service.PollAtAsync(one, _at(12, 5));
    _ = await service.PollAtAsync(other, _at(12, 6));

    await Assert.That(first.Select(static p => p.Outcome).Order()).IsEquivalentTo(
      [StorageChangePollOutcome.CaughtUp, StorageChangePollOutcome.Overtaken], CollectionOrdering.Matching).Because("one start is saved, and the other gives way to it");
    await Assert.That(service.Delivered).IsEquivalentTo(["after"]);

    // The other's clock reads a minute later, so the two starts are not the same position.
    async Task<StorageChangePoll> _laterAsync() {
      service.Time.Advance(TimeSpan.FromMinutes(1));
      return await other.PollAsync(SOURCE, default);
    }
  }

  [Test]
  public async Task AFeedThatCannotBeReadYet_KeepsTheStart_SoAChangeMadeMeanwhileIsDeliveredAsync() {
    var service = new Service(_at(10, 20));
    var instance = service.Instance();
    service.Feed.Failure = new ArgumentException("Change Feed hasn't been enabled on this account, or is currently being enabled.");

    var failed = await service.PollAtAsync(instance, _at(10, 20));
    service.Feed.Record(segment: _at(11), at: _at(11, 10), "while it could not be read");
    service.Feed.LastConsumable = _at(14);
    service.Feed.Failure = null;
    _ = await service.PollAtAsync(instance, _at(15, 30));

    await Assert.That(failed.Outcome).IsEqualTo(StorageChangePollOutcome.Failed);
    await Assert.That(service.Delivered).IsEquivalentTo(["while it could not be read"]);
  }

  /// <summary>
  /// A segment's time is approximate within 15 minutes, so one can hold changes made up to 75 minutes after it, and the SDK
  /// drops the minutes of a segment's time and of the start alike.
  /// </summary>
  [Test]
  [Arguments(10, 5, 9)]
  [Arguments(10, 24, 9)]
  [Arguments(10, 20, 10)]
  [Arguments(10, 59, 10)]
  public async Task AChange_JustAfterTheStart_IsDelivered_ThoughItsSegmentBeganBeforeAsync(int hour, int minute, int segment) {
    var service = new Service(_at(hour, minute));
    var instance = service.Instance();
    _ = await service.PollAtAsync(instance, _at(hour, minute));
    service.Feed.Record(_at(segment), _at(hour, minute).AddSeconds(30), "just after");
    service.Feed.LastConsumable = _at(12);

    _ = await service.PollAtAsync(instance, _at(13, 30));

    await Assert.That(service.Delivered).IsEquivalentTo(["just after"]);
  }

  [Test]
  public async Task TheStart_IsAPositionOfItsOwn_ThatNoTokenCanBeTakenForAsync() {
    var feed = new HourlyChangeFeed();
    var source = new AzureBlobChangeFeedSource(feed, AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions(), new FakeTimeProvider(_at(10, 20)));

    var start = await source.ReadAsync(null, 10, default);
    var after = await source.ReadAsync(start.Cursor, 10, default);

    await Assert.That(start.Changes).IsEmpty();
    await Assert.That(start.Cursor).IsEqualTo("whizbang-start:2026-12-20T10:20:00.0000000+00:00").Because("the SDK's token is a JSON object, so it begins with a brace");
    await Assert.That(after.Cursor).IsEqualTo(start.Cursor).Because("it stays until the feed gives a token");
    await Assert.That(feed.Calls).IsEquivalentTo(["from 2026-12-20T09:05:00.0000000+00:00"]);
  }

  [Test]
  [Arguments("whizbang-start:")]
  [Arguments("whizbang-start:yesterday")]
  [Arguments("whizbang-start:2026-12-20")]
  public async Task AStartThatCannotBeRead_IsRefused_SayingWhatItIsAndWhatToDoAsync(string position) {
    var feed = new HourlyChangeFeed();
    var source = new AzureBlobChangeFeedSource(feed, AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions(), new FakeTimeProvider(_at(10, 20)));

    await Assert.That(async () => await source.ReadAsync(position, 10, default)).Throws<InvalidOperationException>()
      .WithMessageMatching($"*{SOURCE}*'{position}'*wh_storage_change_cursors*");
    await Assert.That(feed.Calls).IsEmpty();
  }

  /// <summary>What was published, by provider id.</summary>
  private sealed class Published : IStorageChangePublisher {
    public List<string> Ids { get; } = [];
    public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
      Ids.Add(change.ProviderEventId);
      return Task.CompletedTask;
    }
  }

  /// <summary>These changes hold no messages, so no scope is ever needed to store any.</summary>
  private sealed class NoScopes : IServiceScopeFactory {
    public IServiceScope CreateScope() => throw new NotSupportedException();
  }

  /// <summary>The first <paramref name="readers"/> reads of a position answer together, so each reader read it before any saved.</summary>
  private sealed class MeetingLedger(IStorageChangeLedger inner, int readers) : IStorageChangeLedger {
    private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public async Task<string?> ReadCursorAsync(string source, CancellationToken cancellationToken) {
      var position = await inner.ReadCursorAsync(source, cancellationToken);
      if (Interlocked.Increment(ref _arrived) == readers) {
        _met.TrySetResult();
      }
      await _met.Task.WaitAsync(cancellationToken);
      return position;
    }

    public Task<IReadOnlyCollection<string>> FindDispatchedAsync(string source, IReadOnlyCollection<string> providerEventIds, CancellationToken cancellationToken) =>
      inner.FindDispatchedAsync(source, providerEventIds, cancellationToken);

    public Task<StorageChangeSaveResult> SaveAsync(StorageChangeSave save, Func<CancellationToken, Task> storeMessages, CancellationToken cancellationToken) =>
      inner.SaveAsync(save, storeMessages, cancellationToken);

    public Task<int> ForgetDispatchedAsync(string source, DateTimeOffset before, CancellationToken cancellationToken) =>
      inner.ForgetDispatchedAsync(source, before, cancellationToken);
  }
}

/// <summary>
/// The change feed as SDK 12.0.0-preview.66 reads it (<c>ChangeFeedFactory.BuildChangeFeed</c>): changes are kept in
/// segments, one per hour that had any; a start is rounded down to its hour; no segment after the last published hour is
/// read; and when none is left there is no page at all, so no continuation token either.
/// </summary>
internal sealed class HourlyChangeFeed : BlobChangeFeedClient {
  private readonly List<(DateTimeOffset Segment, BlobChangeFeedEvent Event)> _records = [];

  /// <summary>The last published hour; <see langword="null"/> while the feed has published none.</summary>
  public DateTimeOffset? LastConsumable { get; set; }

  /// <summary>What every read throws, when set.</summary>
  public Exception? Failure { get; set; }

  public List<string> Calls { get; } = [];

  private readonly List<string> _names = [];

  /// <summary>What the change with this id was recorded as.</summary>
  public string NameOf(string id) => _names[_records.FindIndex(r => r.Event.Id.ToString() == id)];

  /// <summary>Records a new blob in the segment, in segment order.</summary>
  public void Record(DateTimeOffset segment, DateTimeOffset at, string name) {
    _names.Add(name);
    var like = AzureChangeFixtures.ChangeFeedRecords()[0];
    _records.Add((segment, BlobChangeFeedModelFactory.BlobChangeFeedEvent(like.Topic, like.Subject, like.EventType, at, new Guid(_names.Count, 0, 0, new byte[8]), like.EventData, 5, "1")));
  }

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync() {
    Calls.Add("beginning");
    return new Pages(this, 0);
  }

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync(string continuationToken) {
    Calls.Add("continue " + continuationToken);
    return new Pages(this, int.Parse(continuationToken["{\"at\":".Length..^1], CultureInfo.InvariantCulture));
  }

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync(DateTimeOffset? start = null, DateTimeOffset? end = null) {
    Calls.Add("from " + start!.Value.ToString("O", CultureInfo.InvariantCulture));
    var hour = new DateTimeOffset(start.Value.Year, start.Value.Month, start.Value.Day, start.Value.Hour, 0, 0, TimeSpan.Zero);
    return new Pages(this, _records.TakeWhile(r => r.Segment < hour).Count());
  }

  private sealed class Pages(HourlyChangeFeed feed, int start) : AsyncPageable<BlobChangeFeedEvent> {
    public override async IAsyncEnumerable<Page<BlobChangeFeedEvent>> AsPages(string? continuationToken = null, int? pageSizeHint = null) {
      RecordedChangeFeedClient.RefuseContinuation(continuationToken);
      await Task.CompletedTask;
      if (feed.Failure is { } failure) {
        throw failure;
      }
      var at = start;
      while (feed._records.Skip(at).TakeWhile(r => r.Segment <= feed.LastConsumable).Take(pageSizeHint ?? 5000).Select(static r => r.Event).ToList() is { Count: > 0 } page) {
        at += page.Count;
        yield return Page<BlobChangeFeedEvent>.FromValues(page, $"{{\"at\":{at}}}", new NoResponse());
      }
    }
  }
}
