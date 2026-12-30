// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: one poll reads its source until there is nothing more, or a limit of batches. A read that fails is logged and left
/// to the next poll, a source another reader is ahead on is left to it, and a source this instance does not poll is logged
/// and nothing else.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangePoller.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
public class StorageChangePollerTests {
  private const StorageChangeCapabilities FEED = StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable;

  private sealed class Harness {
    public Harness(params IStorageChangeSource[] sources) {
      Sources = sources;
      foreach (var source in sources) {
        Options.Watches[source.Name] = new StorageChangeWatch { Source = source.Name };
      }
    }

    public IStorageChangeSource[] Sources { get; }
    public StorageChangeOptions Options { get; } = new();
    public InMemoryStorageChangeLedger Ledger { get; } = new();
    public RecordingStorageChangePublisher Publisher { get; } = new();
    public FakeLogger<StorageChangePoller> Log { get; } = new();

    public StorageChangePoller Poller(IStorageChangePublisher? publisher = null) =>
      new(Sources, Microsoft.Extensions.Options.Options.Create(Options), new StorageChangeSaveServices(Ledger, publisher ?? Publisher, new NoScopes()),
        new FakeTimeProvider(), Log);
  }

  /// <summary>Another reader of the source, which saves its position while this one is publishing.</summary>
  private sealed class OvertakingReader(IStorageChangeLedger ledger) : IStorageChangePublisher {
    public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) =>
      ledger.SaveAsync(change.Source, read: null, next: "theirs", DateTimeOffset.UnixEpoch);
  }

  /// <summary>These changes hold no messages, so no scope is ever needed to store any.</summary>
  private sealed class NoScopes : IServiceScopeFactory {
    public IServiceScope CreateScope() => throw new NotSupportedException();
  }

  private static StorageChangeBatch _batch(string? cursor, params string[] ids) =>
    new([.. ids.Select(static id => FakeStorageChangeSource.Change(id))], cursor);

  [Test]
  public async Task APoll_ReadsUntilNothingIsLeft_EachBatchFromWhereTheLastEndedAsync() {
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1", "a", "b")).Then(_batch("2", "c"));
    var harness = new Harness(source);
    var poller = harness.Poller();
    var signaled = new List<StorageChangePoll>();
    poller.Polled += signaled.Add;

    var poll = await poller.PollAsync("fake", default);

    await Assert.That(poll).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.CaughtUp, Batches: 3, Changes: 3, Dispatched: 3));
    await Assert.That(source.CursorsRead).IsEquivalentTo([null, "1", "2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(harness.Publisher.Published.Select(e => e.ProviderEventId)).IsEquivalentTo(["a", "b", "c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(signaled).IsEquivalentTo([poll]);
  }

  [Test]
  public async Task APoll_GoesOnPastAStretchWithNothingToReport_WhileThePositionMovesAsync() {
    // A page of a change feed can hold only records that become no change; what follows it must not wait for the next poll.
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1")).Then(_batch("2", "a"));
    var harness = new Harness(source);

    var poll = await harness.Poller().PollAsync("fake", default);

    await Assert.That(poll).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.CaughtUp, 3, 1, 1));
  }

  [Test]
  public async Task APoll_StopsAtItsLimit_AndTheNextOneGoesOnFromThereAsync() {
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1", "a")).Then(_batch("2", "b")).Then(_batch("3", "c"));
    var harness = new Harness(source) { Options = { MaxBatchesPerPoll = 2 } };
    var poller = harness.Poller();

    var first = await poller.PollAsync("fake", default);
    var second = await poller.PollAsync("fake", default);

    await Assert.That(first).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.LimitReached, 2, 2, 2));
    await Assert.That(harness.Log.Collector.GetSnapshot().Single().Message).Contains("limit of 2 batches (2 changes)");
    await Assert.That(second).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.CaughtUp, 2, 1, 1));
  }

  [Test]
  public async Task AReadThatFails_IsLogged_AndTheNextPollReadsAgainFromTheSavedPositionAsync() {
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1", "a")).Then(_batch("2", "b")).Then(_batch("2", "b"));
    var harness = new Harness(source);
    harness.Publisher.FailOn = static e => e.ProviderEventId == "b";
    var poller = harness.Poller();

    var failed = await poller.PollAsync("fake", default);
    harness.Publisher.FailOn = null;
    var next = await poller.PollAsync("fake", default);

    await Assert.That(failed).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.Failed, 1, 1, 1));
    var logged = harness.Log.Collector.GetSnapshot().Single();
    await Assert.That(logged.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(logged.Message).Contains("reading source fake failed after 1 batches");
    await Assert.That(logged.Exception!.Message).IsEqualTo("publish failed for b");
    await Assert.That(source.CursorsRead).IsEquivalentTo([null, "1", "1", "2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(next.Dispatched).IsEqualTo(1);
  }

  [Test]
  public async Task APollTheHostStops_EndsCanceled_AndIsNotLoggedAsAFailureAsync() {
    using var stop = new CancellationTokenSource();
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1", "a"));
    var harness = new Harness(source);
    harness.Publisher.FailOn = _ => {
      stop.Cancel();
      throw new OperationCanceledException(stop.Token);
    };

    await Assert.That(async () => await harness.Poller().PollAsync("fake", stop.Token)).Throws<OperationCanceledException>();
    await Assert.That(harness.Log.Collector.Count).IsEqualTo(0);
  }

  [Test]
  public async Task APollAnotherReaderOvertakes_LeavesTheRestToItAsync() {
    var source = new FakeStorageChangeSource(FEED).Then(_batch("1", "a")).Then(_batch("2", "b"));
    var harness = new Harness(source);

    var poll = await harness.Poller(new OvertakingReader(harness.Ledger)).PollAsync("fake", default);

    await Assert.That(poll).IsEqualTo(new StorageChangePoll("fake", StorageChangePollOutcome.Overtaken, 1, 1, 0));
    await Assert.That(source.CursorsRead.Count).IsEqualTo(1);
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsEqualTo("theirs");
  }

  [Test]
  public async Task ATickOfASourceThisInstanceDoesNotRead_DoesNothing_AndSaysSoAsync() {
    var harness = new Harness(new FakeStorageChangeSource(FEED));
    var poller = harness.Poller();
    var signaled = new List<StorageChangePoll>();
    poller.Polled += signaled.Add;

    var poll = await poller.PollAsync("gone", default);

    await Assert.That(poll).IsEqualTo(new StorageChangePoll("gone", StorageChangePollOutcome.NotConfigured, 0, 0, 0));
    await Assert.That(signaled).IsEquivalentTo([poll]);
    await Assert.That(harness.Log.Collector.GetSnapshot().Single().Message).Contains("source gone").And.Contains("does not read that source");
  }

  [Test]
  public async Task OnlyAWatchedSourceThatNeitherPushesNorIsCalled_IsPolledAsync() {
    var feed = new FakeStorageChangeSource(FEED, name: "feed");
    var queue = new FakeStorageChangeSource(FEED | StorageChangeCapabilities.Push, name: "queue");
    var harness = new Harness(feed, queue, new CalledSource());
    var unwatched = new Harness(feed);
    unwatched.Options.Watches.Clear();

    await Assert.That(harness.Poller().Sources).IsEquivalentTo(["feed"]);
    await Assert.That(unwatched.Poller().Sources).IsEmpty();
    await Assert.That(() => StorageChangePoller.IsPolled(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>A source its provider calls, declaring no <see cref="StorageChangeCapabilities.Push"/>, as nothing makes it do.</summary>
  private sealed class CalledSource : IStorageChangeWebhookSource {
    public string Name => "called";
    public string Provider => "p";
    public string Account => "a";
    public StorageChangeCapabilities Capabilities => StorageChangeCapabilities.AllKinds;
    public string DescribeFix(StorageChangeCapabilities missing) => "none";
    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<StorageChangeWebhookResponse> HandleAsync(
        StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
  }

  [Test]
  public async Task Poller_RefusesAMissingPart_AndRunsWithoutAClockOrALoggerAsync() {
    var harness = new Harness(new FakeStorageChangeSource(FEED));
    var options = Microsoft.Extensions.Options.Options.Create(harness.Options);
    var services = new StorageChangeSaveServices(harness.Ledger, harness.Publisher, new NoScopes());

    await Assert.That(() => new StorageChangePoller(null!, options, services, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangePoller([], null!, services, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangePoller([], options, null!, null, null)).Throws<ArgumentNullException>();
    var bare = new StorageChangePoller(harness.Sources, options, services, null, null);
    await Assert.That((await bare.PollAsync("fake", default)).Outcome).IsEqualTo(StorageChangePollOutcome.CaughtUp);
    await Assert.That(async () => await bare.PollAsync(null!, default)).Throws<ArgumentNullException>();
  }
}
