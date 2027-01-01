// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Component.Tests.DataProtection;

/// <summary>
/// The erasure feed follower as a hosted worker (#2980): it polls at start, again each poll interval on its clock, at once
/// when another instance rings it, and keeps going after a failed poll. Every wait is on the follower's own poll signals.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureFollower.cs</code-under-test>
public class SubjectErasureFollowerLoopTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);

  [Test]
  public async Task TheWorker_PollsAtStart_OnEachInterval_AndAtOnceWhenRungAsync() {
    var store = new FeedStore();
    var clock = new FakeTimeProvider();
    var bus = new RingingBus();
    var options = Options.Create(new SubjectErasureFollowerOptions { PollInterval = TimeSpan.FromSeconds(30) });
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), clock);
    using var follower = new SubjectErasureFollower(store, cache, options, null, null, bus, clock, null);
    var polls = new PollRecorder(follower);

    await follower.StartAsync(CancellationToken.None);
    await polls.WaitForAsync(1);
    store.Head = 1;
    clock.Advance(TimeSpan.FromSeconds(30));
    var onInterval = await polls.WaitForAsync(2);
    store.Head = 2;
    await bus.RingAsync(new SubjectErasedSignal("2"));
    var onRing = await polls.WaitForAsync(3);
    await follower.StopAsync(CancellationToken.None);

    await Assert.That(onInterval.Head).IsEqualTo(1L);
    await Assert.That(onRing.Head).IsEqualTo(2L).Because("a ring polls at once, with no time passing");
    await Assert.That(bus.Unsubscribed).IsTrue();
  }

  [Test]
  public async Task ASequenceSeenAboveTheHead_PollsAtOnce_WithNoTimePassingAsync() {
    // #2852: the central-service client hands the head each key response carries to the follower.
    var store = new FeedStore();
    var clock = new FakeTimeProvider();
    var options = Options.Create(new SubjectErasureFollowerOptions { PollInterval = TimeSpan.FromSeconds(30) });
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), clock);
    using var follower = new SubjectErasureFollower(store, cache, options, null, null, null, clock, null);
    var polls = new PollRecorder(follower);

    await follower.StartAsync(CancellationToken.None);
    await polls.WaitForAsync(1);
    store.Head = 1;
    var woke = follower.SequenceSeen(1);
    var next = await polls.WaitForAsync(2);
    await follower.StopAsync(CancellationToken.None);

    await Assert.That(woke).IsTrue();
    await Assert.That(next.Head).IsEqualTo(1L).Because("the follower pulled at once, with no time passing");
    await Assert.That(next.EvictedThrough).IsEqualTo(1L);
  }

  [Test]
  public async Task AFailedPoll_IsReported_AndTheNextIntervalPollsAgainAsync() {
    var store = new FeedStore { Failure = new TimeoutException("the key store did not answer") };
    var clock = new FakeTimeProvider();
    var options = Options.Create(new SubjectErasureFollowerOptions { PollInterval = TimeSpan.FromSeconds(10) });
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), clock);
    using var follower = new SubjectErasureFollower(store, cache, options, null, null, null, clock, null);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.PollFailed += ex => failed.TrySetResult(ex);
    var polls = new PollRecorder(follower);

    await follower.StartAsync(CancellationToken.None);
    var failure = await failed.Task.WaitAsync(_deadline);
    store.Failure = null;
    clock.Advance(TimeSpan.FromSeconds(10));
    var recovered = await polls.WaitForAsync(1);
    await follower.StopAsync(CancellationToken.None);

    await Assert.That(failure).IsTypeOf<TimeoutException>();
    await Assert.That(recovered.Head).IsEqualTo(0L);
  }

  [Test]
  public async Task StoppingDuringAPoll_EndsTheWorker_AndAFailedPollWithNoListenerIsOnlyLoggedAsync() {
    var store = new FeedStore { Failure = new TimeoutException("the key store did not answer") };
    var clock = new FakeTimeProvider();
    var options = Options.Create(new SubjectErasureFollowerOptions { PollInterval = TimeSpan.FromSeconds(10) });
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), clock);
    using var follower = new SubjectErasureFollower(store, cache, options, null, null, null, clock, null);

    await follower.StartAsync(CancellationToken.None);
    // The first poll fails with no PollFailed listener; the next one, on the interval, waits on the store until stopped.
    await store.FailedOnce.Task.WaitAsync(_deadline);
    store.Failure = null;
    store.Hold = true;
    clock.Advance(TimeSpan.FromSeconds(10));
    await store.Holding.Task.WaitAsync(_deadline);
    await follower.StopAsync(CancellationToken.None);

    await Assert.That(follower.ExecuteTask!.IsCompletedSuccessfully).IsTrue()
      .Because("a poll canceled by the stop ends the worker quietly");
    await Assert.That(follower.EvictedThrough).IsEqualTo(-1L);
  }

  /// <summary>
  /// #3018: a key store that prepares itself at startup (the key database creates its tables in a startup step) is not
  /// asked for the feed before it is ready. The follower's first poll waits for the store, so a starting service logs no
  /// failed poll and reports no degraded erasure component for a store that was only not there yet.
  /// </summary>
  [Test]
  public async Task TheFirstPoll_WaitsForTheKeyStoreToBeReady_AndStoppingMeanwhileEndsTheWorkerAsync() {
    var store = new FeedStore();
    var clock = new FakeTimeProvider();
    var options = Options.Create(new SubjectErasureFollowerOptions { PollInterval = TimeSpan.FromSeconds(30) });
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), clock);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var follower = new SubjectErasureFollower(store, cache, options, null, null, null, clock, null) {
      BeforeFirstPoll = async ct => {
        waiting.TrySetResult();
        await ready.Task.WaitAsync(ct);
      },
    };
    var polls = new PollRecorder(follower);

    await follower.StartAsync(CancellationToken.None);
    await waiting.Task.WaitAsync(_deadline);
    var readsWhileWaiting = store.Reads;
    ready.SetResult();
    await polls.WaitForAsync(1);
    await follower.StopAsync(CancellationToken.None);

    var neverReadyWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var neverReady = new SubjectErasureFollower(store, cache, options, null, null, null, clock, null) {
      BeforeFirstPoll = ct => {
        neverReadyWaiting.TrySetResult();
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
      },
    };
    await neverReady.StartAsync(CancellationToken.None);
    // Stopped only once it waits: on .NET 10 a stop that comes before the pool has picked the worker up cancels its task
    // without running it (ai-docs/flaky-tests.md, Pattern 7), so nothing here would be tested (#3277).
    await neverReadyWaiting.Task.WaitAsync(_deadline);
    await neverReady.StopAsync(CancellationToken.None);

    await Assert.That(readsWhileWaiting).IsEqualTo(0).Because("the store is not asked for the feed before it says it is ready");
    await Assert.That(follower.Fault).IsNull();
    await Assert.That(neverReady.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("a stop while it waits ends the worker quietly");
    await Assert.That(neverReady.EvictedThrough).IsEqualTo(-1L);
  }

  /// <summary>Completes a wait as soon as the follower has completed the given number of polls.</summary>
  private sealed class PollRecorder {
    private readonly Lock _gate = new();
    private readonly List<SubjectErasureFollowerProgress> _polls = [];
    private readonly List<(int Count, TaskCompletionSource<SubjectErasureFollowerProgress> Signal)> _waiters = [];

    public PollRecorder(SubjectErasureFollower follower) => follower.Polled += _add;

    private void _add(SubjectErasureFollowerProgress progress) {
      lock (_gate) {
        _polls.Add(progress);
        foreach (var (_, signal) in _waiters.Where(w => w.Count == _polls.Count)) {
          signal.TrySetResult(progress);
        }
      }
    }

    public Task<SubjectErasureFollowerProgress> WaitForAsync(int count) {
      var signal = new TaskCompletionSource<SubjectErasureFollowerProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
      lock (_gate) {
        if (_polls.Count >= count) {
          return Task.FromResult(_polls[count - 1]);
        }
        _waiters.Add((count, signal));
      }
      return signal.Task.WaitAsync(_deadline);
    }
  }

  /// <summary>A bus that hands a published ring to the subscribed follower.</summary>
  private sealed class RingingBus : ISignalBus {
    private Func<SubjectErasedSignal, ValueTask>? _handler;

    public bool Unsubscribed { get; private set; }

    public ValueTask RingAsync(SubjectErasedSignal signal) => _handler!(signal);

    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal => ValueTask.CompletedTask;

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      _handler = (Func<SubjectErasedSignal, ValueTask>)(object)handler;
      return new Subscription(this);
    }

    private sealed class Subscription(RingingBus bus) : ISignalSubscription {
      public void Dispose() => bus.Unsubscribed = true;
    }
  }

  /// <summary>A key store whose feed has a settable head and no entries, and can fail.</summary>
  private sealed class FeedStore : ISubjectKeyStore {
    public long Head { get; set; }
    public Exception? Failure { get; set; }

    /// <summary>When set, the head read waits until it is canceled.</summary>
    public bool Hold { get; set; }

    public TaskCompletionSource FailedOnce { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _reads;

    /// <summary>How many times the feed's head was asked for.</summary>
    public int Reads => Volatile.Read(ref _reads);

    public async ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _reads);
      if (Failure is { } failure) {
        FailedOnce.TrySetResult();
        throw failure;
      }
      if (Hold) {
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken))) {
          Holding.TrySetResult();
          await canceled.Task;
        }
      }
      return Head;
    }

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<SubjectErasure>>([.. Enumerable.Range((int)afterSequence + 1, (int)Math.Max(0, Head - afterSequence))
        .Select(i => new SubjectErasure(i, SubjectKeySelector.ForSubject(Guid.Empty), [new SubjectKeyRef(Guid.Empty, DataClass.Other)], DateTimeOffset.UnixEpoch))]);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
