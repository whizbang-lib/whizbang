// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.RunControl;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Central.Component.Tests;

/// <summary>
/// #3066: the erasure push. After a destroy commits, the central service publishes the feed's new head on the erasure
/// topic, never before the commit and never for a dry run or a destroy that removed nothing; a publish that fails never
/// fails the destroy and is counted; without a transport nothing is published and nothing fails. A service that receives
/// the notice wakes its follower, which pulls the feed: an idle service cascades with no key call and no poll interval
/// passing, and a repeated, older or out-of-the-feed notice changes nothing the feed does not say.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralErasureNotifier.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/SubjectErasureNoticeWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralClientServiceCollectionExtensions.cs</code-under-test>
public class CentralErasureNoticeTests {
  private static readonly Guid _subject = Guid.Parse("0193b0a0-0000-7000-8000-0000000000f2");
  private static readonly SubjectKeyRef _personal = new(_subject, "PersonalData");

  /// <summary>One broker every host shares: an in-process transport, observed at each publish, which can be made to fail.</summary>
  private sealed class Broker : ITransport {
    private readonly InProcessTransport _inner = new();

    public Func<IMessageEnvelope, TransportDestination, string?, Task>? OnPublish { get; set; }
    public Exception? FailPublish { get; set; }
    public Exception? FailSubscribe { get; set; }
    /// <summary>When set, a subscribe completes it and then waits for its own token, as it does while the datastore is unreachable.</summary>
    public TaskCompletionSource? HoldSubscribe { get; set; }
    // Thread-safe: a service's worker and the central service's own subscribe at once, and a List lost one of the two adds.
    public ConcurrentQueue<(TransportDestination Destination, SubjectErasureNotice? Notice)> Published { get; } = new();
    public ConcurrentQueue<TransportDestination> Subscriptions { get; } = new();

    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => _inner.Capabilities;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      if (OnPublish is { } observe) {
        await observe(envelope, destination, envelopeType);
      }
      if (FailPublish is { } failure) {
        throw failure;
      }
      Published.Enqueue((destination, SubjectErasureTopic.Read(new TransportMessage(envelope, envelopeType))));
      await _inner.PublishAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken);
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      if (FailSubscribe is { } failure) {
        throw failure;
      }
      if (HoldSubscribe is { } waiting) {
        var pending = new TaskCompletionSource<ISubscription>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
        waiting.TrySetResult();
        return pending.Task;
      }
      Subscriptions.Enqueue(destination);
      return _inner.SubscribeBatchAsync(batchHandler, destination, batchOptions, cancellationToken);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();

    /// <summary>Publishes a hand-made notice straight onto the broker, as another publisher would.</summary>
    public Task PublishNoticeAsync(long sequence) =>
      _inner.PublishAsync(SubjectErasureTopic.Envelope(new SubjectErasureNotice(sequence), null, DateTimeOffset.UnixEpoch),
        SubjectErasureTopic.PublishDestination(), SubjectErasureTopic.EnvelopeType);
  }

  private static IEnumerable<SubjectErasureNotice> _notices(Broker broker) =>
    broker.Published.Where(p => p.Destination.Address == SubjectErasureTopic.NAME).Select(p => p.Notice!);

  [Test]
  public async Task ADestroy_PublishesTheFeedsNewHead_OnlyAfterItCommitted_AndOnlyWhenItRemovedKeysAsync() {
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync(services => services.AddWhizbangTransport(_ => broker));
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([_personal]);
    (long Head, bool Completed)? atPublish = null;
    broker.OnPublish = async (_, destination, _) => {
      if (destination.Address == SubjectErasureTopic.NAME) {
        atPublish = (await central.Store.GetErasureSequenceAsync(), central.Registry.Destroys[^1].CompletedAt is not null);
      }
    };
    var keys = eraser.GetRequiredService<ISubjectKeyStore>();

    var preview = await keys.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject), dryRun: true);
    var removed = await keys.DestroyAllAsync(_subject);
    var nothing = await keys.DestroyAllAsync(_subject);
    var metrics = central.App.Services.GetRequiredService<SubjectDataProtectionMetrics>();

    await Assert.That(preview).IsEquivalentTo([_personal]);
    await Assert.That(removed).IsEquivalentTo([_personal]);
    await Assert.That(nothing).IsEmpty();
    await Assert.That(_notices(broker)).IsEquivalentTo([new SubjectErasureNotice(1)])
      .Because("one notice, for the destroy that removed a key: none for the dry run, none for the destroy that removed nothing");
    await Assert.That(atPublish).IsEqualTo((1L, true)).Because("published after the erasure was in the feed and its audit completed");
    await Assert.That(broker.Published.Single(p => p.Destination.Address == SubjectErasureTopic.NAME).Destination.RoutingKey)
      .IsEqualTo(SubjectErasureTopic.PublishDestination().RoutingKey);
    await Assert.That((metrics.NoticesPublished, metrics.NoticePublishFailures)).IsEqualTo((1L, 0L));
  }

  [Test]
  public async Task APublishThatFails_NeverFailsTheDestroy_AndIsLoggedAndCountedAsync() {
    var broker = new Broker { FailPublish = new InvalidOperationException("broker down") };
    var logs = new FakeLogCollector();
    await using var central = await CentralHost.StartAsync(services => {
      services.AddWhizbangTransport(_ => broker);
      services.AddLogging(b => b.AddProvider(new FakeLoggerProvider(logs)));
    });
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([_personal]);

    var removed = await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);
    var metrics = central.App.Services.GetRequiredService<SubjectDataProtectionMetrics>();

    await Assert.That(removed).IsEquivalentTo([_personal]).Because("the destroy committed, and is answered as done");
    await Assert.That(await central.Store.GetErasureSequenceAsync()).IsEqualTo(1L);
    await Assert.That((metrics.NoticesPublished, metrics.NoticePublishFailures)).IsEqualTo((0L, 1L));
    var warning = logs.GetSnapshot().Single(r => r.Category == typeof(CentralErasureNotifier).FullName);
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning.Exception!.Message).IsEqualTo("broker down");
  }

  [Test]
  public async Task WithNoTransport_NothingIsPublished_AndNothingFails_InEitherPlaceAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([_personal]);

    var removed = await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    await worker.StartAsync(CancellationToken.None);
    await worker.ExecuteTask!;
    var metrics = central.App.Services.GetRequiredService<SubjectDataProtectionMetrics>();

    await Assert.That(removed).IsEquivalentTo([_personal]);
    await Assert.That((metrics.NoticesPublished, metrics.NoticePublishFailures)).IsEqualTo((0L, 0L));
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("no transport: the follower polls, and nothing fails");
  }

  [Test]
  public async Task AnErasureTheCentralServiceMakesInProcess_IsAnnouncedToo_AfterItCommittedAsync() {
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync(services => services.AddWhizbangTransport(_ => broker));
    var (orders, _) = await central.EnrollServiceAsync("orders");
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([_personal]);
    long? headAtPublish = null;
    broker.OnPublish = async (_, destination, _) => {
      if (destination.Address == SubjectErasureTopic.NAME) {
        headAtPublish = await central.Store.GetErasureSequenceAsync();
      }
    };

    var eraser = central.App.Services.GetRequiredService<ISubjectEraser>();
    await eraser.EraseSubjectAsync(_subject, dryRun: true);
    var erased = await eraser.EraseSubjectAsync(_subject);

    await Assert.That(erased.Keys).IsEquivalentTo([_personal]);
    await Assert.That(_notices(broker)).IsEquivalentTo([new SubjectErasureNotice(1)]);
    await Assert.That(headAtPublish).IsEqualTo(1L);
    await Assert.That(central.App.Services.GetRequiredService<ISubjectErasureAnnouncer>()).IsTypeOf<CentralErasureNotifier>();
  }

  [Test]
  public async Task AnIdleService_LearnsOfAnErasureThroughThePushAlone_WithNoKeyCallAndNoPollIntervalPassingAsync() {
    // The central service and the service share one broker and one fake clock that never moves: the follower's poll
    // interval never elapses, and the service makes no key call after its first poll, so only the push can wake it.
    var clock = new FakeTimeProvider();
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync(services => {
      services.AddSingleton<TimeProvider>(clock);
      services.AddWhizbangTransport(_ => broker);
    });
    var erasures = new ServiceErasures();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddSingleton<TimeProvider>(clock);
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "orders", "host", 1));
      services.AddWhizbangTransport(_ => broker);
      erasures.Register(services);
    });
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY],
      more: services => services.AddSingleton<TimeProvider>(clock));
    var other = new SubjectKeyRef(Guid.CreateVersion7(), "Financial");
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([_personal, other]);
    var follower = orders.GetRequiredService<SubjectErasureFollower>();
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.Polled += _ => firstPoll.TrySetResult();
    // A poll that fails is retried only at the poll interval, which never passes here: it fails the test at once instead.
    var pollFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.PollFailed += ex => pollFailed.TrySetException(ex);
    await follower.StartAsync(CancellationToken.None);
    await worker.StartAsync(CancellationToken.None);
    try {
      await _idleServicePhasesAsync(central, broker, clock, orders, eraser, erasures, follower, worker, other, firstPoll.Task, pollFailed.Task);
    } finally {
      // Stopped whatever happened, so a failed assertion is reported rather than left behind running workers.
      await follower.StopAsync(CancellationToken.None);
      await worker.StopAsync(CancellationToken.None);
    }
  }

  private static async Task _idleServicePhasesAsync(CentralHost central, Broker broker, FakeTimeProvider clock, IServiceProvider orders,
      IServiceProvider eraser, ServiceErasures erasures, SubjectErasureFollower follower, SubjectErasureNoticeWorker worker,
      SubjectKeyRef other, Task firstPoll, Task pollFailed) {
    await firstPoll;
    await worker.WhenSubscribed;

    await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);
    var cascading = erasures.CascadedAsync(1);
    await await Task.WhenAny(cascading, pollFailed);
    var cascaded = await cascading;

    await Assert.That(cascaded.Removed).IsEquivalentTo([_personal]);
    await Assert.That(clock.GetUtcNow()).IsEqualTo(new FakeTimeProvider().GetUtcNow()).Because("no poll interval passed");
    // The central service's own instances subscribe too, under their own service's subscription.
    await Assert.That(broker.Subscriptions.Where(d => d.Address == SubjectErasureTopic.NAME).Select(d => d.Metadata!["SubscriberName"].GetString()))
      .Contains("orders");
    await Assert.That(orders.GetRequiredService<SubjectDataProtectionMetrics>().NoticesReceived).IsEqualTo(1L);

    // A repeated notice, an older one, and one for a sequence the feed does not have: none erases anything. The last wakes
    // the follower, which reads the feed and stops where the feed does.
    List<(SubjectErasureNotice Notice, bool Woke)> received = [];
    var allThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var polledAfter = new TaskCompletionSource<SubjectErasureFollowerProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.Received += (notice, woke) => {
      lock (received) {
        received.Add((notice, woke));
        if (received.Count == 3) {
          allThree.TrySetResult();
        }
      }
    };
    // Only the notice for 9 rings the follower, so the first poll after these are published is the one it caused.
    var armed = false;
    follower.Polled += progress => {
      if (Volatile.Read(ref armed)) {
        polledAfter.TrySetResult(progress);
      }
    };
    Volatile.Write(ref armed, true);
    await broker.PublishNoticeAsync(1);
    await broker.PublishNoticeAsync(0);
    await broker.PublishNoticeAsync(9);
    await allThree.Task;
    await await Task.WhenAny(polledAfter.Task, pollFailed);
    var progress = await polledAfter.Task;

    await Assert.That(received).IsEquivalentTo(
      [(new SubjectErasureNotice(1), false), (new SubjectErasureNotice(0), false), (new SubjectErasureNotice(9), true)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1)).Because("never past the feed");
    await Assert.That(erasures.Cascaded.Select(e => e.Sequence)).IsEquivalentTo([1L]).Because("a notice never erases on its own");
    await Assert.That((await central.Store.GetManyAsync([other])).Keys).IsEquivalentTo([other]);
    await Assert.That(orders.GetRequiredService<SubjectDataProtectionMetrics>().NoticesReceived).IsEqualTo(4L);
  }

  [Test]
  public async Task AMessageThatIsNotANotice_IsDropped_AndASubscriptionTheBrokerRefuses_LeavesTheFollowerPollingAsync() {
    var broker = new Broker { FailSubscribe = new CapabilityHeldException("the broker belongs to another environment") };
    var logs = new FakeLogCollector();
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddWhizbangTransport(_ => broker);
      services.AddLogging(b => b.AddProvider(new FakeLoggerProvider(logs)));
    });
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    var received = 0;
    worker.Received += (_, _) => received++;

    await worker.StartAsync(CancellationToken.None);
    await worker.ExecuteTask!;
    var message = new TransportMessage(
      SubjectErasureTopic.Envelope(new SubjectErasureNotice(3), null, DateTimeOffset.UnixEpoch), "Some.Other.Type, Elsewhere");
    // A body with no envelope type at all is named by its payload's own type.
    var untyped = new TransportMessage(
      SubjectErasureTopic.Envelope(new SubjectErasureNotice(4), null, DateTimeOffset.UnixEpoch), null);
    await worker.HandleAsync([message, untyped], CancellationToken.None);

    var records = logs.GetSnapshot().Where(r => r.Category == typeof(SubjectErasureNoticeWorker).FullName).ToList();
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(records.Select(r => r.Level)).IsEquivalentTo([LogLevel.Warning, LogLevel.Warning, LogLevel.Warning]);
    await Assert.That(records[0].Exception).IsTypeOf<CapabilityHeldException>();
    await Assert.That(records[1].Message).Contains("Some.Other.Type");
    await Assert.That(records[2].Message).Contains("JsonElement");
    await Assert.That(received).IsEqualTo(0);
    await Assert.That(orders.GetRequiredService<SubjectDataProtectionMetrics>().NoticesReceived).IsEqualTo(0L);
    await Assert.That(broker.Subscriptions).IsEmpty();
  }

  [Test]
  public async Task AClosedRunPermit_PausesTheErasureTopic_AndResumingReopensItAsync() {
    // #2045: a hosted consumer obeys the instance's run permit; a paused or standing-down instance receives nothing.
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddWhizbangTransport(_ => broker);
      services.AddWhizbangRunControl();
    });
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    var controller = orders.GetRequiredService<IWhizbangRunController>();
    await worker.StartAsync(CancellationToken.None);
    await worker.WhenSubscribed;
    var receivedWhileRunning = worker.IsReceiving;

    await controller.HaltAsync(RunHaltReason.Pause, CancellationToken.None);
    var receivedWhilePaused = worker.IsReceiving;
    await controller.ResumeAsync(RunHaltReason.Pause, CancellationToken.None);
    var receivedAfterResuming = worker.IsReceiving;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(receivedWhileRunning).IsTrue();
    await Assert.That(receivedWhilePaused).IsFalse();
    await Assert.That(receivedAfterResuming).IsTrue();
  }

  /// <summary>#2988: a subscribe waits while the datastore is unreachable, and a stop of the run permit does not wait for it.</summary>
  [Test]
  public async Task ASubscribeThatIsWaiting_DoesNotHoldUpAStopOfTheRunPermitAsync() {
    var broker = new Broker { HoldSubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddWhizbangTransport(_ => broker);
      services.AddWhizbangRunControl();
    });
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    await worker.StartAsync(CancellationToken.None);
    await broker.HoldSubscribe.Task;

    await orders.GetRequiredService<IWhizbangRunController>().HaltAsync(RunHaltReason.Pause, CancellationToken.None);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(worker.IsReceiving).IsFalse();
  }

  [Test]
  public async Task BeforeItSubscribes_TheWorkerIsNotReceivingAsync() {
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => services.AddWhizbangTransport(_ => broker));
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();

    await Assert.That(worker.IsReceiving).IsFalse().Because("a worker that has not opened its subscription receives nothing");
    await Assert.That(broker.Subscriptions).IsEmpty();
  }

  [Test]
  public async Task APermitClosedBeforeTheSubscriptionOpens_KeepsItPausedAsync() {
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddWhizbangTransport(_ => broker);
      services.AddWhizbangRunControl();
    });
    var worker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    await orders.GetRequiredService<IWhizbangRunController>().HaltAsync(RunHaltReason.Pause, CancellationToken.None);

    await worker.StartAsync(CancellationToken.None);
    await worker.WhenSubscribed;
    var receiving = worker.IsReceiving;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(receiving).IsFalse();
    await Assert.That(broker.Subscriptions.Select(d => d.Address)).Contains(SubjectErasureTopic.NAME);
  }

  [Test]
  public async Task AServiceWithNoInstanceName_SubscribesAsUnnamed_AndTheCentralServiceSubscribesTooAsync() {
    var broker = new Broker();
    await using var central = await CentralHost.StartAsync(services => services.AddWhizbangTransport(_ => broker));
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => services.AddWhizbangTransport(_ => broker));
    var serviceWorker = orders.GetRequiredService<SubjectErasureNoticeWorker>();
    // The central service's own worker is a hosted service of its app, started with it.
    var centralWorker = central.App.Services.GetRequiredService<SubjectErasureNoticeWorker>();

    await serviceWorker.StartAsync(CancellationToken.None);
    await serviceWorker.WhenSubscribed;
    await centralWorker.WhenSubscribed;
    await serviceWorker.StopAsync(CancellationToken.None);

    var names = broker.Subscriptions.Where(d => d.Address == SubjectErasureTopic.NAME)
      .Select(d => d.Metadata!["SubscriberName"].GetString()!).ToList();
    await Assert.That(names).IsEquivalentTo(["unnamed", "unnamed"]);
  }
}
