// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Transports.RabbitMQ;

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// #3404: a subscribe attempt that fails after its channel is open releases that channel before the error reaches the
/// caller. The consumer worker subscribes again until it succeeds, so a channel kept by every failed attempt would
/// pile up on the connection for as long as the broker stays slow.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQTransport.cs</code-under-test>
public class RabbitMQSubscribeChannelReleaseTests {
  private const string EXCHANGE = "orders";

  private static TransportDestination _destination() =>
    new(EXCHANGE, "#", new Dictionary<string, JsonElement> { ["SubscriberName"] = JsonElement.Parse("\"svc\"") });

  private static async Task<RabbitMQTransport> _transportAsync(Broker broker, ILogger<RabbitMQTransport>? logger = null) {
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(broker.NewChannel()));
    var transport = new RabbitMQTransport(
      connection, new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() },
      new RabbitMQChannelPool(connection, maxChannels: 5), new RabbitMQOptions(), logger);
    await transport.InitializeAsync();
    return transport;
  }

  private static Task<ISubscription> _subscribeAsync(RabbitMQTransport transport) =>
    transport.SubscribeAsync((_, _, _) => Task.CompletedTask, _destination());

  private static Task<ISubscription> _subscribeBatchAsync(RabbitMQTransport transport) =>
    transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions());

  [Test]
  public async Task Subscribe_WhoseDeclareTimesOutTwice_ReleasesBothFailedAttemptsChannels_AndConsumesOnTheThirdAsync() {
    var broker = new Broker { DeclareFailures = 2 };
    await using var transport = await _transportAsync(broker);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));
    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));
    using var subscription = await _subscribeAsync(transport);

    var failed = broker.Channels.Where(c => c.DeclareFailed).ToList();
    await Assert.That(failed).Count().IsEqualTo(2);
    await Assert.That(failed.All(c => c.IsDisposed)).IsTrue()
      .Because("no channel from a failed attempt may stay open on the connection");
    var consuming = broker.Channels.Single(c => c.BasicConsumeAsyncCalled);
    await Assert.That(consuming.IsOpen).IsTrue().Because("the attempt that succeeded keeps the channel it consumes on");
  }

  [Test]
  public async Task BatchSubscribe_WhoseDeclareTimesOut_ReleasesTheFailedAttemptsChannelAsync() {
    var broker = new Broker { DeclareFailures = 1 };
    await using var transport = await _transportAsync(broker);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeBatchAsync(transport));
    using var subscription = await _subscribeBatchAsync(transport);

    await Assert.That(broker.Channels.Single(c => c.DeclareFailed).IsDisposed).IsTrue();
    await Assert.That(broker.Channels.Single(c => c.BasicConsumeAsyncCalled).IsOpen).IsTrue();
  }

  [Test]
  public async Task Subscribe_WhoseConsumeFailsAfterTheDeclares_ReleasesTheChannelAsync() {
    var broker = new Broker { ConsumeFailures = 1 };
    await using var transport = await _transportAsync(broker);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));

    await Assert.That(broker.Channels.Single(c => c.ConsumeFailed).IsDisposed).IsTrue();
  }

  [Test]
  public async Task BatchSubscribe_WhoseConsumeFailsAfterTheDeclares_ReleasesTheChannelAsync() {
    var broker = new Broker { ConsumeFailures = 1 };
    await using var transport = await _transportAsync(broker);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeBatchAsync(transport));

    await Assert.That(broker.Channels.Single(c => c.ConsumeFailed).IsDisposed).IsTrue();
  }

  [Test]
  public async Task Subscribe_WhoseFailedChannelCannotBeReleased_ReportsTheSubscribeFailure_AndLogsTheReleaseFailureAsync() {
    var release = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "connection lost"));
    var broker = new Broker { DeclareFailures = 1, DisposeFailure = release };
    var logger = new CapturingLogger<RabbitMQTransport>();
    await using var transport = await _transportAsync(broker, logger);

    var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));

    await Assert.That(thrown!.Message).Contains("timed out")
      .Because("the failure the caller sees is the subscribe's own, not the release's");
    await Assert.That(logger.EntriesWithExceptions.Any(e => e.Level == LogLevel.Warning
      && e.Message.Contains("svc-orders", StringComparison.Ordinal) && ReferenceEquals(e.Exception, release))).IsTrue()
      .Because("a channel that could not be released is named, never dropped in silence");
  }

  [Test]
  public async Task Subscribe_WhoseFailedChannelCannotBeReleased_WithoutALogger_StillReportsTheSubscribeFailureAsync() {
    var broker = new Broker {
      DeclareFailures = 1,
      DisposeFailure = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "connection lost")),
    };
    await using var transport = await _transportAsync(broker);

    var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));

    await Assert.That(thrown!.Message).Contains("timed out");
  }

  [Test]
  public async Task Subscribe_WhosePrefetchFailsOnTheOpenChannel_ReleasesTheChannelAsync() {
    var broker = new Broker { QosFailures = 1 };
    await using var transport = await _transportAsync(broker);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));
    using var subscription = await _subscribeAsync(transport);

    await Assert.That(broker.Channels.Single(c => c.QosFailed).IsDisposed).IsTrue();
    await Assert.That(broker.Channels.Single(c => c.BasicConsumeAsyncCalled).IsOpen).IsTrue();
  }

  [Test]
  public async Task Subscribe_WhosePrefetchFailsAndItsChannelCannotBeReleased_LogsTheReleaseFailureAsync() {
    var release = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "connection lost"));
    var broker = new Broker { QosFailures = 1, DisposeFailure = release };
    var logger = new CapturingLogger<RabbitMQTransport>();
    await using var transport = await _transportAsync(broker, logger);

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await _subscribeAsync(transport));

    await Assert.That(logger.EntriesWithExceptions.Any(e => e.Level == LogLevel.Warning
      && e.Message.Contains("(not yet named)", StringComparison.Ordinal) && ReferenceEquals(e.Exception, release))).IsTrue()
      .Because("the prefetch fails before the channel is given a queue, and the release failure is still logged");
  }

  /// <summary>A broker whose first declares or consumes fail, as a slow broker's do, on the channels it opens.</summary>
  private sealed class Broker {
    private int _declares;
    private int _consumes;
    private int _qos;

    public int DeclareFailures { get; init; }
    public int ConsumeFailures { get; init; }
    public int QosFailures { get; init; }
    public Exception? DisposeFailure { get; init; }
    public List<ScriptedChannel> Channels { get; } = [];

    public ScriptedChannel NewChannel() {
      var channel = new ScriptedChannel(this);
      lock (Channels) {
        Channels.Add(channel);
      }
      return channel;
    }

    public bool FailsDeclare() => Interlocked.Increment(ref _declares) <= DeclareFailures;

    public bool FailsQos() => Interlocked.Increment(ref _qos) <= QosFailures;

    public bool FailsConsume() => Interlocked.Increment(ref _consumes) <= ConsumeFailures;
  }

  private sealed class ScriptedChannel(Broker broker) : FakeChannel, IChannel {
    public bool DeclareFailed { get; private set; }
    public bool ConsumeFailed { get; private set; }
    public bool QosFailed { get; private set; }

    Task IChannel.BasicQosAsync(uint prefetchSize, ushort prefetchCount, bool global, CancellationToken cancellationToken) {
      if (broker.FailsQos()) {
        QosFailed = true;
        throw new TaskCanceledException("The broker did not answer the prefetch in time.");
      }
      return BasicQosAsync(prefetchSize, prefetchCount, global, cancellationToken);
    }

    Task<QueueDeclareOk> IChannel.QueueDeclareAsync(string queue, bool durable, bool exclusive, bool autoDelete,
        IDictionary<string, object?>? arguments, bool passive, bool noWait, CancellationToken cancellationToken) {
      if (broker.FailsDeclare()) {
        DeclareFailed = true;
        throw new TaskCanceledException("The broker did not answer the declare in time.");
      }
      return QueueDeclareAsync(queue, durable, exclusive, autoDelete, arguments, passive, noWait, cancellationToken);
    }

    Task<string> IChannel.BasicConsumeAsync(string queue, bool autoAck, string consumerTag, bool noLocal, bool exclusive,
        IDictionary<string, object?>? arguments, IAsyncBasicConsumer consumer, CancellationToken cancellationToken) {
      if (broker.FailsConsume()) {
        ConsumeFailed = true;
        throw new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"));
      }
      return BasicConsumeAsync(queue, autoAck, consumerTag, noLocal, exclusive, arguments, consumer, cancellationToken);
    }

    protected override void Dispose(bool disposing) {
      if ((DeclareFailed || QosFailed) && broker.DisposeFailure is not null) {
        throw broker.DisposeFailure;
      }
      base.Dispose(disposing);
    }
  }
}
