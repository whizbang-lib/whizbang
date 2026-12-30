// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Locks;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Core.Component.Tests.StorageChanges;

/// <summary>
/// #3241: the storage change worker as a hosted worker. One instance of the fleet reads each watched source, holding its
/// lock, and another takes over when it stops or loses the lock; a read that found nothing waits the poll interval on the
/// worker's clock, while a push source is read again at once; a failed read is reported and read again; with no watch the
/// worker ends at once. Every wait is on the worker's own signals.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeWorker.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#one-reader-per-source</docs>
public class StorageChangeWorkerTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan _poll = TimeSpan.FromMinutes(1);

  private sealed class Fleet {
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    public InMemoryNamedLockStore Store { get; }
    public InMemoryStorageChangeLedger Ledger { get; } = new();
    public RecordingPublisher Publisher { get; } = new();

    public Fleet() {
      Store = new InMemoryNamedLockStore(Time);
    }

    public StorageChangeSaveServices Services => new(Ledger, Publisher, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    public NamedLocks Locks() => new(Store, new LockOptions(), Time, () => Guid.CreateVersion7(), () => null, new NullSink(),
      NullLogger<NamedLocks>.Instance);

    public StorageChangeWorker Worker(IStorageChangeSource source, StorageChangeOptions? options = null, NamedLocks? locks = null,
        ILocks? inner = null) {
      options ??= _watching();
      return new StorageChangeWorker([source], Options.Create(options), Services, inner ?? locks ?? Locks(), Time, null);
    }
  }

  private static StorageChangeOptions _watching() {
    var options = new StorageChangeOptions { PollInterval = _poll };
    options.Watches["all"] = new StorageChangeWatch();
    return options;
  }

  private sealed class NullSink : ILockEventSink {
    public ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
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

  private static TaskCompletionSource<string> _signal(Action<Action<string>> subscribe) {
    var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    subscribe(name => done.TrySetResult(name));
    return done;
  }

  [Test]
  public async Task ASourceItsProviderCalls_IsNotRead_AndTakesNoLockAsync() {
    var fleet = new Fleet();
    using var worker = fleet.Worker(new CalledSource());
    var reading = 0;
    worker.ReadingStarted += _ => reading++;

    await worker.StartAsync(default);
    await worker.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That(reading).IsEqualTo(0).Because("any instance answers a call, so nothing reads it and nothing holds its lock");
  }

  /// <summary>A source with a watch and nothing to read.</summary>
  private sealed class CalledSource : IStorageChangeWebhookSource {
    public string Name => "called";
    public string Provider => "p";
    public string Account => "a";
    public StorageChangeCapabilities Capabilities => StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push;

    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<StorageChangeWebhookResponse> HandleAsync(
        StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
  }

  [Test]
  public async Task TheWorker_DispatchesWhatIsThere_ThenWaitsThePollIntervalBeforeReadingAgainAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    using var worker = fleet.Worker(source);
    var passes = new Passes(worker);
    var started = _signal(h => worker.ReadingStarted += h);

    await worker.StartAsync(CancellationToken.None);
    var reading = await started.Task.WaitAsync(_deadline);
    var first = await passes.WaitForAsync(1);
    var idle = await passes.WaitForAsync(2);
    source.Record(StorageChangeKind.ObjectDeleted, "uploads", "a.txt");
    var readsBeforeTheInterval = source.Reads;
    fleet.Time.Advance(_poll);
    var third = await passes.WaitForAsync(3);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(reading).IsEqualTo("mem");
    await Assert.That(first.Dispatched).IsEqualTo(1);
    await Assert.That(idle.Read).IsEqualTo(0).Because("a read that found something is followed at once by another");
    await Assert.That(readsBeforeTheInterval).IsEqualTo(2).Because("after a read that found nothing, the worker waits the interval");
    await Assert.That(third.Dispatched).IsEqualTo(1);
    await Assert.That(fleet.Publisher.Published.Select(e => e.GetType())).IsEquivalentTo(
      [typeof(StorageObjectCreated), typeof(StorageObjectDeleted)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task AnotherInstance_WaitsWhileTheLockIsHeld_AndTakesOverWhenTheReaderStopsAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    using var first = fleet.Worker(source);
    using var second = fleet.Worker(source);
    var firstStarted = _signal(h => first.ReadingStarted += h);
    var heldElsewhere = _signal(h => second.HeldElsewhere += h);
    var secondStarted = _signal(h => second.ReadingStarted += h);
    var secondPasses = new Passes(second);

    await first.StartAsync(CancellationToken.None);
    await firstStarted.Task.WaitAsync(_deadline);
    await second.StartAsync(CancellationToken.None);
    var held = await heldElsewhere.Task.WaitAsync(_deadline);
    await first.StopAsync(CancellationToken.None);
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    fleet.Time.Advance(_poll);
    var takenOver = await secondStarted.Task.WaitAsync(_deadline);
    var pass = await secondPasses.WaitForAsync(1);
    await second.StopAsync(CancellationToken.None);

    await Assert.That(held).IsEqualTo("mem");
    await Assert.That(takenOver).IsEqualTo("mem");
    await Assert.That(pass.Dispatched).IsEqualTo(1);
  }

  [Test]
  public async Task AReaderThatLosesItsLock_StopsReading_AndAsksForItAgainAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    var locks = fleet.Locks();
    using var worker = fleet.Worker(source, locks: locks);
    var starts = 0;
    var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var passes = new Passes(worker);
    worker.ReadingStarted += _ => {
      if (Interlocked.Increment(ref starts) == 2) {
        restarted.TrySetResult();
      }
    };

    await worker.StartAsync(CancellationToken.None);
    await passes.WaitForAsync(1);
    var admin = new LockAdministration(locks, () => null);
    var holding = (await admin.ListHoldingsAsync("whizbang.storage-change-reader", CancellationToken.None)).Single();
    await admin.ForceReleaseAsync(holding.Token, "test", "lose the reader's lock", CancellationToken.None);
    // The session renews at a third of its 30 second lease; the refused renewal loses it.
    fleet.Time.Advance(TimeSpan.FromSeconds(10));
    await restarted.Task.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(starts).IsEqualTo(2);
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task AFailedRead_IsReported_AndReadAgainAfterTheIntervalAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time) { FailNextRead = new TimeoutException("unreachable") };
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    using var worker = fleet.Worker(source);
    var failed = new TaskCompletionSource<(string, Exception)>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.ReadFailed += (name, ex) => failed.TrySetResult((name, ex));
    var passes = new Passes(worker);

    await worker.StartAsync(CancellationToken.None);
    var (name, failure) = await failed.Task.WaitAsync(_deadline);
    fleet.Time.Advance(_poll);
    var pass = await passes.WaitForAsync(1);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(name).IsEqualTo("mem");
    await Assert.That(failure).IsTypeOf<TimeoutException>();
    await Assert.That(pass.Dispatched).IsEqualTo(1);
  }

  [Test]
  public async Task APushSource_IsReadAgainAtOnce_WithoutWaitingTheIntervalAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("push", capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push,
      timeProvider: fleet.Time);
    source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    using var worker = fleet.Worker(source);
    var passes = new Passes(worker);

    await worker.StartAsync(CancellationToken.None);
    await passes.WaitForAsync(1);
    source.Record(StorageChangeKind.ObjectDeleted, "uploads", "a.txt");
    var second = await passes.WaitForAsync(2);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(second.Dispatched).IsEqualTo(1).Because("the push read waited for the change; no time passed");
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("a stop during a push read ends the worker quietly");
  }

  [Test]
  public async Task WithNoWatch_TheWorkerEndsAtOnce_AndReadsNothingAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    using var worker = fleet.Worker(source, new StorageChangeOptions());

    await worker.StartAsync(CancellationToken.None);
    await worker.ExecuteTask!.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(source.Reads).IsEqualTo(0);
  }

  [Test]
  public async Task StoppingWhileAnotherInstanceHoldsTheLock_EndsTheWorkerQuietlyAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    using var holder = fleet.Worker(source);
    using var waiter = fleet.Worker(source);
    var holderStarted = _signal(h => holder.ReadingStarted += h);
    var heldElsewhere = _signal(h => waiter.HeldElsewhere += h);

    await holder.StartAsync(CancellationToken.None);
    await holderStarted.Task.WaitAsync(_deadline);
    await waiter.StartAsync(CancellationToken.None);
    await heldElsewhere.Task.WaitAsync(_deadline);
    await waiter.StopAsync(CancellationToken.None);
    await holder.StopAsync(CancellationToken.None);

    await Assert.That(waiter.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(holder.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task ALockStoreThatCannotBeReached_IsReported_AndTheLockIsAskedForAgainAsync() {
    var fleet = new Fleet();
    var source = new InMemoryStorageChangeSource("mem", timeProvider: fleet.Time);
    var locks = new FailingOnceLocks(fleet.Locks());
    using var worker = fleet.Worker(source, locks: null, inner: locks);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.ReadFailed += (_, ex) => failed.TrySetResult(ex);
    var started = _signal(h => worker.ReadingStarted += h);

    await worker.StartAsync(CancellationToken.None);
    var failure = await failed.Task.WaitAsync(_deadline);
    fleet.Time.Advance(_poll);
    var reading = await started.Task.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(failure).IsTypeOf<InvalidOperationException>();
    await Assert.That(reading).IsEqualTo("mem").Because("the lock is asked for again after the interval, and taken");
    await Assert.That(locks.Calls).IsEqualTo(2);
  }

  /// <summary>Named locks whose first session request fails, as when the lock store cannot be reached.</summary>
  private sealed class FailingOnceLocks(ILocks inner) : ILocks {
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<ILockSession> AcquireSessionAsync<TLock>(string key, LockAcquireOptions? options = null, CancellationToken cancellationToken = default)
        where TLock : ISessionLock =>
      Interlocked.Increment(ref _calls) == 1
        ? Task.FromException<ILockSession>(new InvalidOperationException("the lock store cannot be reached"))
        : inner.AcquireSessionAsync<TLock>(key, options, cancellationToken);

    public Task<LockGrant> AcquireAsync<TLock>(string key, Guid operationId, LockAcquireOptions? options = null, CancellationToken cancellationToken = default)
        where TLock : IOperationLock => throw new NotSupportedException();
    public Task<IReadOnlyList<LockGrant>> AcquireAsync(IReadOnlyList<LockUse> uses, Guid operationId, LockAcquireOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<LockVacancy>> ReleaseAsync<TLock>(Guid operationId, CancellationToken cancellationToken = default) where TLock : IOperationLock =>
      throw new NotSupportedException();
    public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<LockRefusedWait>> CancelWaitAsync(Guid operationId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }

  [Test]
  public async Task Constructor_RefusesAMissingPartAsync() {
    var fleet = new Fleet();
    var options = Options.Create(_watching());
    var locks = fleet.Locks();

    await Assert.That(() => new StorageChangeWorker(null!, options, fleet.Services, locks, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeWorker([], null!, fleet.Services, locks, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeWorker([], options, null!, locks, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeWorker([], options, fleet.Services, null!, null, null)).Throws<ArgumentNullException>();
  }
}
