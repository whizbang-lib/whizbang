// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Resilience;
using Whizbang.Core.Transports;
using Whizbang.Transports.RabbitMQ.Tests;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// #3401: the shared broker is reached as a service reaches it. A connection whose handshake the broker dropped, and a
/// subscription whose declare it did not answer in time, are made again; any other refusal is the test's answer.
/// </summary>
/// <code-under-test>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/RabbitMqTestBroker.cs</code-under-test>
public class RabbitMqTestBrokerTests {
  private static readonly RabbitMQOptions _noWait = new() {
    InitialRetryDelay = TimeSpan.Zero,
    MaxRetryDelay = TimeSpan.Zero,
  };

  private static readonly SubscriptionResilienceOptions _noWaitResilience = new() {
    InitialRetryDelay = TimeSpan.Zero,
    MaxRetryDelay = TimeSpan.Zero,
  };

  /// <summary>The broker's answer to a handshake it gave up on: the client reads the connection's end.</summary>
  private static BrokerUnreachableException _handshakeDropped() =>
    new(new PossibleAuthenticationFailureException("Possibly caused by authentication failure",
      new EndOfStreamException("Pipe is completed.")));

  /// <summary>The transport's answer to a declare the broker did not answer in time.</summary>
  private static InvalidOperationException _declareTimedOut() =>
    new("RabbitMQ operation timed out while creating subscription for exchange 'orders', queue 'orders-sub'.",
      new TaskCanceledException("A task was canceled."));

  [Test]
  public async Task ConnectAsync_WhenTheBrokerDropsTheFirstHandshake_ConnectsOnTheNextAttempt_AndSaysWhyAsync(
      CancellationToken cancellationToken) {
    var expected = new FakeConnection(() => Task.FromResult<IChannel>(new FakeChannel()));
    var factory = new ScriptedConnectionFactory(attempt => attempt == 1
      ? Task.FromException<IConnection>(_handshakeDropped())
      : Task.FromResult<IConnection>(expected));
    var report = new List<string>();

    var connection = await RabbitMqTestBroker.ConnectAsync(factory, _noWait, report.Add, cancellationToken);

    await Assert.That(connection).IsSameReferenceAs(expected);
    await Assert.That(factory.Attempts).IsEqualTo(2);
    await Assert.That(report).Contains(line => line.Contains("attempt 1", StringComparison.Ordinal)
      && line.Contains("None of the specified endpoints were reachable", StringComparison.Ordinal))
      .Because("a connection that is retried until the test's limit must still say what the broker answered");
  }

  [Test]
  public async Task ConnectAsync_WhenTheBrokerKeepsRefusing_KeepsRetrying_AndSaysItIsStillRetryingAsync(
      CancellationToken cancellationToken) {
    var expected = new FakeConnection(() => Task.FromResult<IChannel>(new FakeChannel()));
    var factory = new ScriptedConnectionFactory(attempt => attempt <= 10
      ? Task.FromException<IConnection>(_handshakeDropped())
      : Task.FromResult<IConnection>(expected));
    var report = new List<string>();

    var connection = await RabbitMqTestBroker.ConnectAsync(factory, _noWait, report.Add, cancellationToken);

    await Assert.That(connection).IsSameReferenceAs(expected);
    await Assert.That(factory.Attempts).IsEqualTo(11);
    await Assert.That(report).Contains(line => line.Contains("still failing after 10 attempts", StringComparison.Ordinal))
      .Because("past the first attempts the retry reports only every tenth, and the test's output still shows it");
  }

  [Test]
  public async Task SubscribeRetryingTimeoutsAsync_WhenTheBrokerDoesNotAnswerTheFirstDeclareInTime_SubscribesOnTheNextAttempt_AndSaysWhyAsync(
      CancellationToken cancellationToken) {
    var expected = new NoSubscription();
    var attempts = 0;
    var report = new List<string>();

    var subscription = await RabbitMqTestBroker.SubscribeRetryingTimeoutsAsync(
      _ => ++attempts == 1 ? Task.FromException<ISubscription>(_declareTimedOut()) : Task.FromResult<ISubscription>(expected),
      _noWaitResilience, report.Add, cancellationToken);

    await Assert.That(subscription).IsSameReferenceAs(expected);
    await Assert.That(attempts).IsEqualTo(2);
    await Assert.That(report).Contains(line => line.Contains("attempt 1", StringComparison.Ordinal)
      && line.Contains("timed out while creating subscription", StringComparison.Ordinal));
  }

  [Test]
  public async Task SubscribeRetryingTimeoutsAsync_WhenTheTransportRefusesForAnotherReason_ThrowsThatRefusalWithoutRetryingAsync(
      CancellationToken cancellationToken) {
    var attempts = 0;
    var refusal = new InvalidOperationException("Failed to create RabbitMQ subscription.",
      new IOException("The broker refused the queue's arguments."));

    var thrown = await Assert.That(async () => await RabbitMqTestBroker.SubscribeRetryingTimeoutsAsync(
      _ => { attempts++; return Task.FromException<ISubscription>(refusal); },
      _noWaitResilience, _ => { }, cancellationToken)).Throws<InvalidOperationException>();

    await Assert.That(thrown).IsSameReferenceAs(refusal);
    await Assert.That(attempts).IsEqualTo(1);
  }

  [Test]
  public async Task SubscribeRetryingTimeoutsAsync_WhenTheTestIsCanceled_StopsRetryingAsync() {
    using var canceled = new CancellationTokenSource();
    var attempts = 0;

    await Assert.That(async () => await RabbitMqTestBroker.SubscribeRetryingTimeoutsAsync(
      _ => {
        attempts++;
        canceled.Cancel();
        return Task.FromException<ISubscription>(_declareTimedOut());
      },
      _noWaitResilience, _ => { }, canceled.Token)).Throws<OperationCanceledException>();

    await Assert.That(attempts).IsEqualTo(1).Because("the transport's timeout is retried only while the test still runs");
  }

  private sealed class NoSubscription : ISubscription {
#pragma warning disable CS0067 // never raised: the subscription stands in for one the transport made
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067

    public bool IsActive => true;

    public Task PauseAsync() => Task.CompletedTask;

    public Task ResumeAsync() => Task.CompletedTask;

    public void Dispose() { }
  }
}
