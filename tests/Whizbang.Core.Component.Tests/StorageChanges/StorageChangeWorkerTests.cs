// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.RunControl;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Core.Component.Tests.StorageChanges;

/// <summary>
/// #3241: the storage change worker as a hosted worker. It receives from each watched source that pushes its changes, on
/// every instance at once, and from no other; a receive that fails is reported and tried again after a delay on the worker's
/// clock; each receive holds the instance's run permit; with nothing to receive from it ends at once. Every wait
/// is on the worker's own signals.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeWorker.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#a-source-that-pushes</docs>
public class StorageChangeWorkerTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);
  private const StorageChangeCapabilities QUEUE = StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push;

  private sealed class Fleet {
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    public InMemoryStorageChangeLedger Ledger { get; } = new();
    public RecordingPublisher Publisher { get; } = new();

    public StorageChangeSaveServices Services => new(Ledger, Publisher, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    public InMemoryStorageChangeSource Queue() => new("queue", capabilities: QUEUE, timeProvider: Time);

    public StorageChangeWorker Worker(IStorageChangeSource source, StorageChangeOptions? options = null, WhizbangRunPermit? permit = null) =>
      new([source], Options.Create(options ?? _watching()), Services, permit, Time, null);
  }

  private static StorageChangeOptions _watching() {
    var options = new StorageChangeOptions();
    options.Watches["all"] = new StorageChangeWatch();
    return options;
  }

  private sealed class RecordingPublisher : IStorageChangePublisher {
    public ConcurrentQueue<IStorageChangeEvent> Published { get; } = new();

    public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
      Published.Enqueue(change);
      return Task.CompletedTask;
    }
  }

  /// <summary>Every pass, in order, and a wait for the n-th.</summary>
  private sealed class Passes {
    private readonly List<StorageChangePass> _passes = [];
    private readonly List<(int Count, TaskCompletionSource<StorageChangePass> Done)> _waiters = [];

    public Passes(StorageChangeWorker worker) => worker.Dispatched += _add;

    private void _add(StorageChangePass pass) {
      lock (_passes) {
        _passes.Add(pass);
        foreach (var (_, done) in _waiters.Where(w => w.Count == _passes.Count)) {
          done.TrySetResult(pass);
        }
      }
    }

    public Task<StorageChangePass> WaitForAsync(int count) {
      lock (_passes) {
        if (_passes.Count >= count) {
          return Task.FromResult(_passes[count - 1]);
        }
        var done = new TaskCompletionSource<StorageChangePass>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add((count, done));
        return done.Task.WaitAsync(_deadline);
      }
    }
  }

  [Test]
  public async Task TheWorker_DispatchesEachChangeAsItIsPushed_AndStopsQuietlyWhileItWaitsForOneAsync() {
    var fleet = new Fleet();
    var source = fleet.Queue();
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    using var worker = fleet.Worker(source);
    var passes = new Passes(worker);

    await worker.StartAsync(CancellationToken.None);
    await passes.WaitForAsync(1);
    source.Record(StorageChangeKind.ObjectDeleted, "uploads", "a.txt");
    var second = await passes.WaitForAsync(2);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(second.Dispatched).IsEqualTo(1).Because("the receive waited for the change; no time passed");
    await Assert.That(fleet.Publisher.Published.Select(e => e.GetType())).IsEquivalentTo(
      [typeof(StorageObjectCreated), typeof(StorageObjectDeleted)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task EveryInstanceReceives_AtOnce_WithNothingToWaitForAsync() {
    var fleet = new Fleet();
    // Both instances' receives are in the source at the same time, which one reader at a time would never let happen.
    var source = new MeetingSource(expected: 2);
    using var first = fleet.Worker(source);
    using var second = fleet.Worker(source);

    await first.StartAsync(CancellationToken.None);
    await second.StartAsync(CancellationToken.None);
    await source.AllIn.WaitAsync(_deadline);
    await first.StopAsync(CancellationToken.None);
    await second.StopAsync(CancellationToken.None);

    await Assert.That(first.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(second.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  /// <summary>A pushing source whose receives wait for a change that never comes, and that says when enough wait at once.</summary>
  private sealed class MeetingSource(int expected, Action? onRead = null) : IStorageChangeSource {
    private readonly TaskCompletionSource _allIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _in;

    public Task AllIn => _allIn.Task;
    public string Name => "meeting";
    public string Provider => "p";
    public string Account => "a";
    public StorageChangeCapabilities Capabilities => QUEUE;
    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
      onRead?.Invoke();
      if (Interlocked.Increment(ref _in) == expected) {
        _allIn.TrySetResult();
      }
      await Task.Delay(Timeout.Infinite, cancellationToken); // review-checks:allow waits on cancellation only, never on time; the worker's stop is the signal
      return StorageChangeBatch.Empty(cursor);
    }

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  [Test]
  public async Task AFailedReceive_IsReported_AndTriedAgainAfterTheDelayAsync() {
    var fleet = new Fleet();
    var source = fleet.Queue();
    source.FailNextRead = new TimeoutException("unreachable");
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    var options = _watching();
    options.ReceiveRetryDelay = TimeSpan.FromSeconds(7);
    using var worker = fleet.Worker(source, options);
    var failed = new TaskCompletionSource<(string, Exception)>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.ReceiveFailed += (name, ex) => failed.TrySetResult((name, ex));
    var passes = new Passes(worker);

    await worker.StartAsync(CancellationToken.None);
    var (name, failure) = await failed.Task.WaitAsync(_deadline);
    var readsBeforeTheDelay = source.Reads;
    fleet.Time.Advance(options.ReceiveRetryDelay);
    var pass = await passes.WaitForAsync(1);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(name).IsEqualTo("queue");
    await Assert.That(failure).IsTypeOf<TimeoutException>();
    await Assert.That(readsBeforeTheDelay).IsEqualTo(1);
    await Assert.That(pass.Dispatched).IsEqualTo(1);
  }

  [Test]
  public async Task AStopDuringTheDelay_EndsTheWorkerQuietlyAsync() {
    var fleet = new Fleet();
    var source = fleet.Queue();
    source.FailNextRead = new TimeoutException("unreachable");
    using var worker = fleet.Worker(source);
    var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.ReceiveFailed += (_, _) => failed.TrySetResult();

    await worker.StartAsync(CancellationToken.None);
    await failed.Task.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(source.Reads).IsEqualTo(1);
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task EveryReceive_IsAHoldOfTheInstancesRunPermit_AndAStoppedPermitEndsTheWorkerAsync() {
    var fleet = new Fleet();
    var permit = new WhizbangRunPermit();
    var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var receiving = fleet.Worker(new MeetingSource(expected: 1, () => held.TrySetResult(permit.Held)), permit: permit);
    var stopped = new WhizbangRunPermit();
    await stopped.ChangeAsync(RunState.Stopped, CancellationToken.None);
    var source = fleet.Queue();
    using var standingDown = fleet.Worker(source, permit: stopped);

    await receiving.StartAsync(CancellationToken.None);
    var whileReceiving = await held.Task.WaitAsync(_deadline);
    await receiving.StopAsync(CancellationToken.None);
    await standingDown.StartAsync(CancellationToken.None);
    await standingDown.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That(whileReceiving).IsEqualTo(1).Because("a pause or a stand-down waits for the receive in hand and starts no other");
    await Assert.That(source.Reads).IsEqualTo(0);
  }

  [Test]
  public async Task APolledSource_ASourceItsProviderCalls_AndOneNoWatchWants_AreNotReceivedFromAsync() {
    var fleet = new Fleet();
    var polled = new InMemoryStorageChangeSource("feed", capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable);
    var unwatched = fleet.Queue();
    using var feed = fleet.Worker(polled);
    using var called = fleet.Worker(new CalledSource());
    using var idle = fleet.Worker(unwatched, new StorageChangeOptions());

    foreach (var worker in (StorageChangeWorker[])[feed, called, idle]) {
      await worker.StartAsync(CancellationToken.None);
      await worker.ExecuteTask!.WaitAsync(_deadline);
    }

    await Assert.That(polled.Reads).IsEqualTo(0).Because("its schedule reads it");
    await Assert.That(unwatched.Reads).IsEqualTo(0);
  }

  /// <summary>A source with a watch and nothing to read: reading it throws.</summary>
  private sealed class CalledSource : IStorageChangeWebhookSource {
    public string Name => "called";
    public string Provider => "p";
    public string Account => "a";
    public StorageChangeCapabilities Capabilities => QUEUE;

    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<StorageChangeWebhookResponse> HandleAsync(
        StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
  }

  [Test]
  public async Task Constructor_RefusesAMissingPart_AndRunsUnderNoControlWithoutAPermitAsync() {
    var fleet = new Fleet();
    var options = Options.Create(_watching());

    await Assert.That(() => new StorageChangeWorker(null!, options, fleet.Services, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeWorker([], null!, fleet.Services, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeWorker([], options, null!, null, null, null)).Throws<ArgumentNullException>();
    using var bare = new StorageChangeWorker([], options, fleet.Services, null, null, null);
    await Assert.That(bare.RunPermit.IsRunning).IsTrue();
  }
}
