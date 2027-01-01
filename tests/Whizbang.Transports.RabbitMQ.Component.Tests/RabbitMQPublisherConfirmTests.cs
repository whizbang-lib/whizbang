// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// A publish is sent only once the broker has confirmed it (#3369). The channel double answers each publish with a task the
/// test completes, as a tracked publish on a real channel does; the clock is fake, so no test waits on real time.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQTransport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/PublisherConfirmWait.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQChannelPool.cs</code-under-test>
[Timeout(60_000)]
public class RabbitMQPublisherConfirmTests {
  private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);
  private static readonly TransportDestination _destination = new("confirm-exchange", "orders.placed");

  [Test]
  public async Task RentedChannel_IsOpenedWithTrackedConfirmsAndNoThrottleAsync(CancellationToken cancellationToken) {
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(new RecordingChannel()));
    using var pool = new RabbitMQChannelPool(connection, maxChannels: 1);

    using var rented = await pool.RentAsync(cancellationToken);

    var options = connection.ChannelOptions.Single();
    await Assert.That(options).IsNotNull().Because("a channel opened without options does not confirm publishes");
    await Assert.That(options!.PublisherConfirmationsEnabled).IsTrue();
    await Assert.That(options.PublisherConfirmationTrackingEnabled).IsTrue();
    await Assert.That(options.OutstandingPublisherConfirmationsRateLimiter).IsNull()
      .Because("the client's own limiter delays a batch past 64 pending publishes by up to a second each and refuses one past 256");
  }

  [Test]
  public async Task PublishAsync_CompletesOnlyOnceConfirmedAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);

    var publish = transport.PublishAsync(RabbitTestWire.NewEnvelope(), _destination, cancellationToken: cancellationToken);
    await Assert.That(publish.IsCompleted).IsFalse();
    broker.Confirm(0);

    await publish;
  }

  [Test]
  public async Task PublishAsync_NoConfirmInTime_FailsAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var clock = new ArmingClock();
    var transport = await _transportAsync(broker, clock);

    var publish = transport.PublishAsync(RabbitTestWire.NewEnvelope(), _destination, cancellationToken: cancellationToken);
    clock.Advance(_limit);
    var failure = await Assert.That(async () => await publish).Throws<InvalidOperationException>();

    await Assert.That(failure!.InnerException).IsTypeOf<TimeoutException>();
    await Assert.That(failure.InnerException!.Message).Contains("00:00:30");
  }

  [Test]
  public async Task PublishAsync_NoLimit_WaitsUntilConfirmedAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var clock = new ArmingClock();
    var transport = await _transportAsync(broker, clock, new RabbitMQOptions { PublishConfirmTimeout = TimeSpan.Zero });

    var publish = transport.PublishAsync(RabbitTestWire.NewEnvelope(), _destination, cancellationToken: cancellationToken);
    clock.Advance(TimeSpan.FromDays(1));
    await Assert.That(publish.IsCompleted).IsFalse();
    broker.Confirm(0);

    await publish;
  }

  [Test]
  public async Task PublishAsync_CallerCancels_IsCanceledNotTimedOutAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    var publish = transport.PublishAsync(RabbitTestWire.NewEnvelope(), _destination, cancellationToken: caller.Token);
    await caller.CancelAsync();

    await Assert.That(async () => await publish).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task PublishBatchAsync_SendsEveryItemBeforeTheFirstConfirmAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);

    var publish = transport.PublishBatchAsync(_items(5), _destination, cancellationToken);
    await Assert.That(broker.Channel.Published).Count().IsEqualTo(5).Because("the confirm round trips overlap");
    await Assert.That(publish.IsCompleted).IsFalse();
    for (var i = 0; i < 5; i++) {
      broker.Confirm(i);
    }

    await Assert.That((await publish).All(r => r.Success)).IsTrue();
  }

  [Test]
  public async Task PublishBatchAsync_UnconfirmedItem_FailsAndTheConfirmedOneSucceedsAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var clock = new ArmingClock();
    var transport = await _transportAsync(broker, clock);
    var items = _items(2);

    var publish = transport.PublishBatchAsync(items, _destination, cancellationToken);
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    broker.Confirm(1);
    // The limit starts again once the confirm has been taken in; only then may the clock pass it.
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    clock.Advance(_limit);
    var results = await publish;

    await Assert.That(results[0].MessageId).IsEqualTo(items[0].MessageId);
    await Assert.That(results[0].Success).IsFalse();
    await Assert.That(results[0].Error).Contains("TimeoutException");
    await Assert.That(results[0].Reason).IsEqualTo(MessageFailureReason.TransportException);
    await Assert.That(results[1].Success).IsTrue().Because("the broker confirmed it");
  }

  [Test]
  public async Task PublishBatchAsync_EachConfirmStartsTheWaitAgainAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var clock = new ArmingClock();
    var transport = await _transportAsync(broker, clock);

    var publish = transport.PublishBatchAsync(_items(2), _destination, cancellationToken);
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(20));
    broker.Confirm(0);
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(20));
    broker.Confirm(1);

    await Assert.That((await publish).All(r => r.Success)).IsTrue()
      .Because("40 seconds passed, but the broker was never silent for 30");
  }

  [Test]
  public async Task PublishBatchAsync_CallerCancels_IsCanceledAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    var publish = transport.PublishBatchAsync(_items(2), _destination, caller.Token);
    await caller.CancelAsync();

    await Assert.That(async () => await publish).Throws<OperationCanceledException>();
  }

  /// <summary>
  /// The broker closes the channel of a publish to an exchange that is gone. The declaration is cached, so without
  /// forgetting it every retry would publish to the missing exchange again.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ChannelClosedUnderAPublish_TheNextPublishDeclaresTheExchangeAgainAsync(bool batch, CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);

    var first = _publishAsync(transport, batch, cancellationToken);
    broker.Refuse(0, new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange")));
    await Assert.That(await first).IsFalse();
    var second = _publishAsync(transport, batch, cancellationToken);
    broker.Confirm(1);

    await Assert.That(await second).IsTrue();
    await Assert.That(broker.Channel.DeclaredExchanges).Count().IsEqualTo(2);
  }

  /// <summary>A refused message says nothing about the exchange, so the cached declaration stays.</summary>
  [Test]
  public async Task RefusedPublish_FailsAndKeepsTheDeclarationAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var transport = await _transportAsync(broker);

    var first = _publishAsync(transport, batch: true, cancellationToken);
    broker.Refuse(0, new PublishException(1, isReturn: false));
    await Assert.That(await first).IsFalse();
    var second = _publishAsync(transport, batch: true, cancellationToken);
    broker.Confirm(1);

    await Assert.That(await second).IsTrue();
    await Assert.That(broker.Channel.DeclaredExchanges).Count().IsEqualTo(1);
  }

  /// <summary>
  /// A batch holds every stream of an exchange, so an item waiting on a slow queue must not fail the ones the broker is
  /// still confirming: any confirm shows the broker is not silent, not only the one being waited for.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_AConfirmOutOfOrder_StartsTheWaitAgainAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var clock = new ArmingClock();
    var transport = await _transportAsync(broker, clock);

    var publish = transport.PublishBatchAsync(_items(3), _destination, cancellationToken);
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(20));
    broker.Confirm(1);
    await clock.WaitForArmedAsync(_limit, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(20));
    broker.Confirm(0);
    broker.Confirm(2);

    await Assert.That((await publish).All(r => r.Success)).IsTrue();
  }

  [Test]
  public async Task PublishBatchAsync_AnItemThatCannotBeSerialized_FailsAloneAsync(CancellationToken cancellationToken) {
    var channel = new RecordingChannel();
    var transport = await RabbitTestWire.NewInitializedTransportAsync(new FakeConnection(() => Task.FromResult<IChannel>(channel)));
    var items = _items(3);
    var envelope = RabbitTestWire.NewEnvelope();
    items[1] = items[1] with {
      Envelope = new MessageEnvelope<NotRegistered> {
        MessageId = envelope.MessageId,
        Payload = new NotRegistered(),
        Hops = envelope.Hops,
        DispatchContext = envelope.DispatchContext,
      },
    };

    var results = await transport.PublishBatchAsync(items, _destination, cancellationToken);

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, false, true])).IsTrue();
  }

  /// <summary>A message reported as failed is sent again, so one the broker confirmed before the connection went is not.</summary>
  [Test]
  public async Task PublishBatchAsync_ConnectionLostHalfway_FailsOnlyWhatWasNotConfirmedAsync(CancellationToken cancellationToken) {
    var broker = new PendingConfirms();
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(broker.Channel));
    var transport = await RabbitTestWire.NewInitializedTransportAsync(connection);

    var publish = transport.PublishBatchAsync(_items(4), _destination, cancellationToken);
    broker.Confirm(0);
    broker.Confirm(2);
    connection.IsOpen = false;
    broker.Refuse(1, _closed());
    broker.Refuse(3, _closed());
    var results = await publish;

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, false, true, false])).IsTrue();
    await Assert.That(broker.Channel.Published).Count().IsEqualTo(4).Because("nothing is sent on a connection that is gone");
  }

  /// <summary>
  /// The broker refuses some messages by closing the channel, which leaves every other unconfirmed item of the batch
  /// unanswered. Each of those is sent again by itself, so the one at fault is the only one that fails. The pool holds one
  /// channel, so the batch's own must be back in it first.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_AnItemThatClosesTheChannel_FailsAloneAsync(CancellationToken cancellationToken) {
    var items = _items(4);
    var bad = items[1].MessageId.ToString();
    var sent = 0;
    var channel = new RecordingChannel {
      PublishConfirm = (id, _) => ++sent is 1 || (sent > items.Count && id != bad) ? Task.CompletedTask : Task.FromException(_closed()),
    };
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(channel));
    using var pool = new RabbitMQChannelPool(connection, maxChannels: 1);
    await using var transport = new RabbitMQTransport(connection, RabbitTestWire.JsonOptions, pool, new RabbitMQOptions());
    await transport.InitializeAsync(cancellationToken);

    var results = await transport.PublishBatchAsync(items, _destination, cancellationToken);

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, false, true, true])).IsTrue();
    await Assert.That(results.Select(r => r.MessageId).SequenceEqual(items.Select(i => i.MessageId))).IsTrue();
    await Assert.That(channel.Published.Skip(4).Select(p => p.Properties.MessageId)
      .SequenceEqual(items.Skip(1).Select(i => i.MessageId.ToString()))).IsTrue()
      .Because("what was confirmed is not sent again, and the rest keeps its order");
  }

  /// <summary>
  /// An exchange its consumer provisions is never declared by a publisher, so sending item by item asks for it again. Once
  /// it is gone, the items left fail as unroutable, and what was confirmed stays sent.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_SendingItemByItem_ToAnExchangeItsConsumerProvisions_NeverDeclaresItAsync(CancellationToken cancellationToken) {
    var items = _items(4);
    var bad = items[2].MessageId.ToString();
    var sent = 0;
    var checks = 0;
    var channel = new RecordingChannel {
      PublishConfirm = (id, _) => ++sent is 1 || (sent > items.Count && id != bad) ? Task.CompletedTask : Task.FromException(_closed()),
      ExchangeCheck = () => ++checks < 3 ? Task.CompletedTask : Task.FromException(_closed()),
    };
    var transport = await RabbitTestWire.NewInitializedTransportAsync(new FakeConnection(() => Task.FromResult<IChannel>(channel)));
    var provisioned = _destination with {
      Metadata = new Dictionary<string, JsonElement> {
        [CommandInboxNaming.RequireProvisionedEntityMetadataKey] = JsonElement.Parse("true"),
      },
    };

    var results = await transport.PublishBatchAsync(items, provisioned, cancellationToken);

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, true, false, false])).IsTrue();
    await Assert.That(results[2].Error).Contains(nameof(AlreadyClosedException));
    await Assert.That(results[3].Error).Contains(nameof(UnroutableDestinationException));
    await Assert.That(channel.DeclaredExchanges).IsEmpty();
  }

  /// <summary>Sending item by item stops when the broker falls silent or the connection goes, or each item would wait out the limit.</summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task PublishBatchAsync_SendingItemByItem_StopsWhenTheBrokerIsGoneAsync(bool silent, CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var sent = 0;
    FakeConnection connection = null!;
    var channel = new RecordingChannel {
      PublishConfirm = (_, token) => {
        if (++sent <= 3) {
          return Task.FromException(_closed());
        }
        connection.IsOpen = silent;
        return silent ? new TaskCompletionSource().Task.WaitAsync(token) : Task.FromException(_closed());
      },
    };
    connection = new FakeConnection(() => Task.FromResult<IChannel>(channel));
    var transport = await RabbitTestWire.NewInitializedTransportAsync(connection, timeProvider: clock);

    var publish = transport.PublishBatchAsync(_items(3), _destination, cancellationToken);
    clock.Advance(_limit);
    var results = await publish;

    await Assert.That(results.Count(r => !r.Success)).IsEqualTo(3);
    await Assert.That(sent).IsEqualTo(4);
  }

  private static AlreadyClosedException _closed() => new(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED"));

  /// <summary>A payload no JSON context knows.</summary>
  private sealed record NotRegistered;

  /// <summary>Publishes one message on the single or the bulk path; whether it was reported as sent.</summary>
  private static async Task<bool> _publishAsync(RabbitMQTransport transport, bool batch, CancellationToken cancellationToken) {
    if (batch) {
      return (await transport.PublishBatchAsync(_items(1), _destination, cancellationToken)).Single().Success;
    }
    try {
      await transport.PublishAsync(RabbitTestWire.NewEnvelope(), _destination, cancellationToken: cancellationToken);
      return true;
    } catch (InvalidOperationException) {
      return false;
    }
  }

  private static Task<RabbitMQTransport> _transportAsync(PendingConfirms broker, TimeProvider? clock = null, RabbitMQOptions? options = null) =>
    RabbitTestWire.NewInitializedTransportAsync(
      new FakeConnection(() => Task.FromResult<IChannel>(broker.Channel)), options, timeProvider: clock);

  private static List<BulkPublishItem> _items(int count) =>
    [.. Enumerable.Range(0, count).Select(i => RabbitTestWire.NewEnvelope($"item-{i}")).Select(envelope => new BulkPublishItem {
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName,
      MessageId = envelope.MessageId.Value,
      RoutingKey = "orders.placed",
    })];

  /// <summary>A channel whose publishes stay unconfirmed until the test answers them, in the order they were sent.</summary>
  private sealed class PendingConfirms {
    private readonly List<TaskCompletionSource> _pending = [];

    public PendingConfirms() => Channel = new RecordingChannel {
      PublishConfirm = (_, token) => {
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(confirm);
        return confirm.Task.WaitAsync(token);
      }
    };

    public RecordingChannel Channel { get; }

    public void Confirm(int publish) => _pending[publish].SetResult();

    public void Refuse(int publish, Exception answer) => _pending[publish].SetException(answer);
  }
}
