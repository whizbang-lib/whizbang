// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using ECommerce.Contracts.Events;
using ECommerce.RabbitMQ.Integration.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace ECommerce.RabbitMQ.Integration.Tests.Workflows;

/// <summary>
/// A dispatch with a future <see cref="DispatchOptions.ScheduledFor"/> through two running services and a real broker
/// (#3413): the publishing service stores the message in its outbox for its time, its outbox pickup leaves it there while
/// it is not due, and once it is due the message is published to RabbitMQ and the receiving service's receptor runs.
/// </summary>
/// <remarks>
/// <para>
/// Time. What is due is decided on the publishing service's database clock, so the test does not wait for a clock: the
/// messages are scheduled thirty days ahead, and a message's time is made to pass by setting its row's
/// <c>scheduled_for</c> just before the database's now.
/// </para>
/// <para>
/// Stored. A dispatch returns before its outbox row is written (the rows of a stream are written in batches, in the order
/// they were dispatched), so each scheduled message is followed by an ordinary one on its stream, and the test waits for
/// that one to be published: the scheduled row was written with it or before it.
/// </para>
/// <para>
/// "Not before it is due" is proven twice by something that did happen. The ordinary message behind the scheduled one
/// went out: the drain walked that stream past the scheduled row and left it. And a second message, scheduled the same
/// way on another stream, has its time pass first: only the outbox claim can bring it back, and it is awaited at the
/// receiving service. The claim that took it read the outbox while the first message was there and not due, and left
/// it: nothing of the first was published or received by then.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/dispatch-patterns</docs>
[Category("Integration")]
[Category("Workflow")]
[NotInParallel("RabbitMQ")]
public class ScheduledDispatchTests {
  private static RabbitMqIntegrationFixture? _fixture;

  [Before(Test)]
  [RequiresUnreferencedCode("Test code - reflection allowed")]
  [RequiresDynamicCode("Test code - reflection allowed")]
  public async Task SetupAsync(CancellationToken cancellationToken) {
    _fixture = await SharedRabbitMqFixtureSource.GetFixtureAsync(cancellationToken);
    await _fixture.CleanupDatabaseAsync(cancellationToken);
  }

  [Test]
  [Timeout(240_000)]
  public async Task AScheduledPublish_StaysInTheOutboxUntilItIsDue_ThenIsPublishedOverRabbitMq_AndReceivedAsync(CancellationToken testToken) {
    var fixture = _fixture ?? throw new InvalidOperationException("Fixture not initialized");
    // A hang detector inside the test's timeout: every step waits on its own signal, and nothing passes or fails on
    // elapsed time unless the test hangs, when the failure names the step and what the outbox holds.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(180)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "starting" };
    var received = new ReceivedProbe<ProductCreatedEvent>();
    var published = new PublishedProbe();
    var registry = fixture.BffHost.Services.GetRequiredService<IReceptorRegistry>();
    var drain = fixture.InventoryHost.Services.GetHostedWorkers().OfType<OutboxDrainWorker>().Single();
    var completions = fixture.InventoryHost.Services.GetHostedWorkers().OfType<OutboxCompletionFlushWorker>().Single();
    // Each pass the completion flush reports, kept until it is read: the outbox is read again after each, never on a timer.
    var flushed = Channel.CreateUnbounded<byte>();
    void onFlushed() => flushed.Writer.TryWrite(0);
    // Where the receiving service takes a message off the broker: once per message received.
    registry.Register<ProductCreatedEvent>(received, LifecycleStage.PreInboxInline);
    drain.OnOutboxMessagePublished += published.On;
    completions.OnWorkProcessingIdle += onFlushed;
    try {
      var due = await _databaseNowPlusAsync(fixture, TimeSpan.FromDays(30), cancellationToken);
      var (scheduledStream, witnessStream) = (Whizbang.Core.ValueObjects.TrackedGuid.New().Value, Whizbang.Core.ValueObjects.TrackedGuid.New().Value);
      var scheduled = _product(scheduledStream, "scheduled");
      var witness = _product(witnessStream, "witness");

      step.Name = "dispatching the scheduled messages, each followed by an ordinary one on its stream";
      var scheduledId = (await fixture.Dispatcher.PublishAsync(scheduled, new DispatchOptions().WithScheduledFor(due))).MessageId.Value;
      var behindScheduledId = (await fixture.Dispatcher.PublishAsync(_product(scheduledStream, "behind-scheduled"))).MessageId.Value;
      var witnessId = (await fixture.Dispatcher.PublishAsync(witness, new DispatchOptions().WithScheduledFor(due))).MessageId.Value;
      var behindWitnessId = (await fixture.Dispatcher.PublishAsync(_product(witnessStream, "behind-witness"))).MessageId.Value;
      step.Name = "waiting for the ordinary message behind each scheduled one to be published";
      await published.PublishedAsync(behindScheduledId).WaitAsync(cancellationToken);
      await published.PublishedAsync(behindWitnessId).WaitAsync(cancellationToken);

      await Assert.That(await _isWaitingUntilAsync(fixture, scheduledId, due, cancellationToken)).IsTrue()
        .Because("the dispatch stores the message in the outbox for the time it was scheduled for, and the drain that "
          + $"published the message behind it left it there ({await _describeAsync(fixture)})");
      await Assert.That(await _isWaitingUntilAsync(fixture, witnessId, due, cancellationToken)).IsTrue();
      await Assert.That(published.CountOf(scheduledId) + published.CountOf(witnessId)).IsEqualTo(0);

      step.Name = "making the witness's time pass and waiting for the receiving service to receive it";
      // Only the outbox claim can send it now.
      await Assert.That(await _makeDueAsync(fixture, witnessId, cancellationToken)).IsEqualTo(1);
      await received.ReceivedAsync(witness.Name).WaitAsync(cancellationToken);

      await Assert.That(published.CountOf(scheduledId)).IsEqualTo(0)
        .Because("the claim that took the message that was due left the one that was not");
      await Assert.That(received.CountOf(scheduled.Name)).IsEqualTo(0);
      await Assert.That(await _isWaitingUntilAsync(fixture, scheduledId, due, cancellationToken)).IsTrue()
        .Because("the scheduled message is still in the outbox, unpublished, for its time");

      step.Name = "making the scheduled message's time pass and waiting for the receiving service to receive it";
      await Assert.That(await _makeDueAsync(fixture, scheduledId, cancellationToken)).IsEqualTo(1);
      await received.ReceivedAsync(scheduled.Name).WaitAsync(cancellationToken);
      step.Name = "waiting for the scheduled message's completion to land";
      // The publish's completion is queued after the drain reports the publish, lands after it, and is followed by the
      // flush's report, so the read after that report sees it.
      while (await _isPendingAsync(fixture, scheduledId, cancellationToken)) {
        _ = await flushed.Reader.ReadAsync(cancellationToken);
      }

      // Not "once": the outbox publishes at least once, and a stream drained again before a completion lands sends its
      // message again. What is asserted is that it was sent only after its time, and that it is done.
      await Assert.That(published.CountOf(scheduledId)).IsGreaterThanOrEqualTo(1)
        .Because("once due, the message is published to the broker, and its row is completed");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException(
        $"The test hung while {step.Name}. Received: {string.Join(", ", received.Names)}. {await _describeAsync(fixture)}");
    } finally {
      completions.OnWorkProcessingIdle -= onFlushed;
      drain.OnOutboxMessagePublished -= published.On;
      _ = registry.Unregister<ProductCreatedEvent>(received, LifecycleStage.PreInboxInline);
    }
  }

  // A product created event on the stream given; its name says which of the test's messages it is.
  private static ProductCreatedEvent _product(Guid stream, string role) => new() {
    ProductId = stream,
    Name = $"{role}-{stream:N}",
    Description = "Published by the scheduled dispatch test",
    Price = 1.00m,
  };

  // A time the given span after the publishing service's database now, to the second.
  private static async Task<DateTimeOffset> _databaseNowPlusAsync(RabbitMqIntegrationFixture fixture, TimeSpan span, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(fixture.InventoryConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT date_trunc('second', NOW())", connection);
    var now = (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    return new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)) + span;
  }

  // Whether the message's outbox row waits, unpublished, for exactly the time given.
  private static async Task<bool> _isWaitingUntilAsync(RabbitMqIntegrationFixture fixture, Guid messageId, DateTimeOffset due, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(fixture.InventoryConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("""
      SELECT EXISTS (SELECT 1 FROM inventory.wh_outbox
                     WHERE message_id = $1 AND scheduled_for = $2 AND processed_at IS NULL AND published_at IS NULL)
      """, connection);
    command.Parameters.Add(new NpgsqlParameter { Value = messageId });
    command.Parameters.Add(new NpgsqlParameter { Value = due });
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  // Whether the message's outbox row is still to be published or completed.
  private static async Task<bool> _isPendingAsync(RabbitMqIntegrationFixture fixture, Guid messageId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(fixture.InventoryConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(
      "SELECT EXISTS (SELECT 1 FROM inventory.wh_outbox WHERE message_id = $1 AND processed_at IS NULL AND published_at IS NULL)", connection);
    command.Parameters.Add(new NpgsqlParameter { Value = messageId });
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  // Makes the message's time pass on the database's clock; the number of rows it was set on.
  private static async Task<int> _makeDueAsync(RabbitMqIntegrationFixture fixture, Guid messageId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(fixture.InventoryConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(
      "UPDATE inventory.wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = $1 AND scheduled_for > NOW()", connection);
    command.Parameters.Add(new NpgsqlParameter { Value = messageId });
    return await command.ExecuteNonQueryAsync(cancellationToken);
  }

  // What the publishing service's outbox holds, for a failure's report.
  private static async Task<string> _describeAsync(RabbitMqIntegrationFixture fixture) {
    try {
      await using var connection = new NpgsqlConnection(fixture.InventoryConnectionString);
      await connection.OpenAsync(CancellationToken.None);
      await using var command = new NpgsqlCommand("""
        SELECT 'outbox: ' || coalesce((SELECT string_agg(right(message_id::text, 6) || ' stream=' || right(coalesce(stream_id::text, 'none'), 6)
                 || ' status=' || status::text || ' attempts=' || attempts::text || ' leased=' || (instance_id IS NOT NULL)::text
                 || ' due=' || coalesce(scheduled_for::text, 'now') || ' published=' || (published_at IS NOT NULL)::text
                 || ' processed=' || (processed_at IS NOT NULL)::text, ' | ' ORDER BY created_at, message_id) FROM inventory.wh_outbox), 'none')
          || '; now: ' || NOW()::text
        """, connection);
      return (string)(await command.ExecuteScalarAsync(CancellationToken.None))!;
    } catch (NpgsqlException ex) {
      return $"The outbox could not be read: {ex.Message}";
    }
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Records each outbox message the publishing service's drain reports published.</summary>
  private sealed class PublishedProbe {
    private readonly ConcurrentDictionary<Guid, int> _counts = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _signals = new();

    public Task PublishedAsync(Guid messageId) => _signal(messageId).Task;

    public int CountOf(Guid messageId) => _counts.GetValueOrDefault(messageId);

    public void On(OutboxMessagePublishedEvent published) {
      _ = _counts.AddOrUpdate(published.MessageId, 1, static (_, count) => count + 1);
      _signal(published.MessageId).TrySetResult();
    }

    private TaskCompletionSource _signal(Guid messageId) =>
      _signals.GetOrAdd(messageId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }

  /// <summary>
  /// Counts each product created event the receiving service takes off the broker, by its name. Generic so the receptor
  /// generator leaves it alone: the test registers the one instance it reads.
  /// </summary>
  private sealed class ReceivedProbe<TEvent> : IReceptor<TEvent> where TEvent : ProductCreatedEvent {
    private readonly ConcurrentDictionary<string, int> _counts = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _signals = new();

    public IEnumerable<string> Names => _counts.Keys;

    public Task ReceivedAsync(string name) => _signal(name).Task;

    public int CountOf(string name) => _counts.GetValueOrDefault(name);

    public ValueTask HandleAsync(TEvent message, CancellationToken cancellationToken = default) {
      _ = _counts.AddOrUpdate(message.Name, 1, static (_, count) => count + 1);
      _signal(message.Name).TrySetResult();
      return ValueTask.CompletedTask;
    }

    private TaskCompletionSource _signal(string name) =>
      _signals.GetOrAdd(name, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }
}
