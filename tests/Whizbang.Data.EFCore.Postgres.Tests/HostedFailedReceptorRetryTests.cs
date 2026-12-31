// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;
using Whizbang.Testing.MultiService;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A message whose receptor throws is tried again by a service started the way a consumer starts it, and the retry runs
/// the receptor again: a schedule occurrence the outbox drain delivers (#3364), and a message another service sent,
/// handled at <see cref="LifecycleStage.PostInboxInline"/> (#3364) or by a receptor with no <c>[FireAt]</c> (#3427).
/// The host's own workers do everything: nothing here
/// calls a claim, a worker or a receptor. The receptor's dependency throws exactly once, and each test waits on the
/// row's own completion signal, so a row completed without its receptor having succeeded fails the count, never a
/// timeout.
/// </summary>
/// <remarks>
/// A failed row is offered again after a backoff the database computes (a minute after the first failure). A trigger in
/// the test's own database makes a retry due the moment the failure is recorded, so the test waits on the retry and
/// never on that minute; nothing else about the failure's write is changed.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
/// <docs>messaging/inbox-pattern</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedFailedReceptorRetryTests {
  private const string TOPIC = "inbox";
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
  // A hop's timestamp is carried, never compared: a fixed instant keeps the test off the clock.
  private static readonly DateTimeOffset _hopTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task AnOccurrenceWhoseReceptorThrowsOnce_IsRetried_RunsItsReceptorTwice_AndCompletesOnceAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedretry", cancellationToken: cancellationToken);
    var truncator = new ScriptedTruncator(failures: 1);
    // The row's completion signal: its completion being queued, which the drain does once the row is done.
    var completions = new RecordingCompletions(truncator);
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, truncator, out _, commits: null, completions: completions);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      await _makeRetriesDueAtOnceAsync(database.ConnectionString, "wh_outbox", cancellationToken);

      step.Name = "scheduling a prefix truncate and waiting for its occurrence's outbox row to complete";
      var stream = (Guid)TrackedGuid.New();
      await host.Services.GetRequiredService<IScheduleManager>().CreateAsync(PrefixTruncateSchedule.Recurring(
        "hosted-retry-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: false),
        TimeSpan.FromDays(3650), (Guid)TrackedGuid.New()) with { StartAt = _alreadyDue }, cancellationToken);
      await completions.OccurrenceCompleted.WaitAsync(cancellationToken);

      await Assert.That(truncator.Calls).IsEqualTo(2)
        .Because("the receptor threw on the first attempt, so the retry runs it again before the row completes");
      await Assert.That(truncator.DistinctOccurrences).IsEqualTo(1)
        .Because("both runs are the same occurrence: the second is its retry, not another fire of the schedule");

      step.Name = "waiting for the queued writes to land";
      await host.Services.GetRequiredService<IQueuedWritesLandedSignal>().WaitForAllLandedAsync(cancellationToken);
      var occurrenceId = truncator.OccurrenceId!.Value;
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_outbox WHERE message_id = @id AND processed_at IS NULL AND published_at IS NULL", occurrenceId, cancellationToken))
        .IsEqualTo(0L).Because("the retried occurrence is completed, so it is not offered again");
      // #3406: an occurrence has one run row. The failed attempt was recorded on it, and the retry that succeeded is
      // its outcome, at the second attempt, with the failure still readable beside it.
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_schedule_runs WHERE occurrence_id = @id", occurrenceId, cancellationToken))
        .IsEqualTo(1L).Because("the retry is recorded on the occurrence's own row, not on a second one");
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_schedule_runs WHERE occurrence_id = @id AND status = 4 AND attempts = 2 AND error_message LIKE '%the attempt fails%'",
          occurrenceId, cancellationToken))
        .IsEqualTo(1L).Because("the row says succeeded at the second attempt, and keeps the first attempt's failure");

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(truncator.Calls).IsEqualTo(2).Because("a completed occurrence is never run a third time");
      await Assert.That(completions.Count).IsEqualTo(1).Because("the row's completion is queued exactly once");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AReceivedMessageWhosePostInboxInlineReceptorThrowsOnce_IsRetried_RunsItsReceptorTwice_AndIsCommittedOnceAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout; see the test above.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedinretry", cancellationToken: cancellationToken);
    var truncator = new ScriptedTruncator(failures: 1);
    var commits = new RecordingCommits();
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, truncator, out var wire, commits);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      await _makeRetriesDueAtOnceAsync(database.ConnectionString, "wh_inbox_state", cancellationToken);

      step.Name = "delivering a message from another service and waiting for its inbox row's completion to be queued";
      // The built-in prefix-truncate receptor handles another service's copy at PostInboxInline. The message arrives
      // over the wire as another service's publish does: a typed envelope whose hop names a service that is not this one.
      var messageId = (Guid)TrackedGuid.New();
      var committed = commits.For(messageId);
      var envelope = new MessageEnvelope<ScheduledPrefixTruncate> {
        MessageId = MessageId.From(messageId),
        Payload = new ScheduledPrefixTruncate((Guid)TrackedGuid.New(), ThroughVersion: 7, Archive: false),
        Hops = [
          new MessageHop { Type = HopType.Current, Timestamp = _hopTime, ServiceInstance = ServiceInstanceInfo.Unknown }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      };
      var envelopeType =
#pragma warning disable RS0030 // versioned on purpose: the envelope type a publisher writes on the wire
        $"Whizbang.Core.Observability.MessageEnvelope`1[[{TypeNameFormatter.AssemblyQualifiedName(typeof(ScheduledPrefixTruncate))}]], Whizbang.Core";
#pragma warning restore RS0030
      await wire.PublishAsync(envelope, new TransportDestination(TOPIC), envelopeType, cancellationToken: cancellationToken);
      await committed.WaitAsync(cancellationToken);

      await Assert.That(truncator.Calls).IsEqualTo(2)
        .Because("the receptor threw on the first attempt, so the row is not completed until its retry has run the receptor again");
      await Assert.That(truncator.DistinctOccurrences).IsEqualTo(1).Because("both runs are the one message");
      await Assert.That(truncator.OccurrenceId).IsEqualTo(messageId);

      step.Name = "waiting for the queued writes to land";
      await host.Services.GetRequiredService<IQueuedWritesLandedSignal>().WaitForAllLandedAsync(cancellationToken);
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_inbox WHERE message_id = @id", messageId, cancellationToken))
        .IsEqualTo(0L).Because("the completed row is gone from the inbox, so it is not offered again");

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(truncator.Calls).IsEqualTo(2).Because("a completed message is never run a third time");
      await Assert.That(commits.CountFor(messageId)).IsEqualTo(1).Because("the row's completion is queued exactly once");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AReceivedMessageWhoseReceptorHasNoFireAt_AndThrowsOnce_IsRetried_RunsItsReceptorTwice_AndIsCommittedOnceAsync(CancellationToken testToken) {
    // #3427: a receptor with no [FireAt], as the generator registers it for this assembly, handles a received message
    // before its inbox row is completed. It once ran detached, after the completion: its failure was logged, the row was
    // gone, and this test's second run never came.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the first test
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hosteddefretry", cancellationToken: cancellationToken);
    var commits = new RecordingCommits();
    var messageId = (Guid)TrackedGuid.New();
    HostedAttributeFreeReceptor.FailOnceFor(messageId);
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, new ScriptedTruncator(failures: 0), out var wire, commits);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      await _makeRetriesDueAtOnceAsync(database.ConnectionString, "wh_inbox_state", cancellationToken);

      step.Name = "delivering an event from another service and waiting for its inbox row's completion to be queued";
      var committed = commits.For(messageId);
      var envelope = new MessageEnvelope<HostedAttributeFreeReceived> {
        MessageId = MessageId.From(messageId),
        Payload = new HostedAttributeFreeReceived((Guid)TrackedGuid.New()),
        Hops = [
          new MessageHop { Type = HopType.Current, Timestamp = _hopTime, ServiceInstance = ServiceInstanceInfo.Unknown }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      };
      var envelopeType =
#pragma warning disable RS0030 // versioned on purpose: the envelope type a publisher writes on the wire
        $"Whizbang.Core.Observability.MessageEnvelope`1[[{TypeNameFormatter.AssemblyQualifiedName(typeof(HostedAttributeFreeReceived))}]], Whizbang.Core";
#pragma warning restore RS0030
      await wire.PublishAsync(envelope, new TransportDestination(TOPIC), envelopeType, cancellationToken: cancellationToken);
      await committed.WaitAsync(cancellationToken);

      await Assert.That(HostedAttributeFreeReceptor.RunsFor(messageId)).IsEqualTo(2)
        .Because("the receptor threw on the first attempt, so the row is not completed until its retry has run the receptor again");

      step.Name = "waiting for the queued writes to land";
      await host.Services.GetRequiredService<IQueuedWritesLandedSignal>().WaitForAllLandedAsync(cancellationToken);
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_inbox WHERE message_id = @id", messageId, cancellationToken))
        .IsEqualTo(0L).Because("the completed row is gone from the inbox, so it is not offered again");

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(HostedAttributeFreeReceptor.RunsFor(messageId)).IsEqualTo(2)
        .Because("the receptor runs once per attempt: never at both its inline position and the detached stage");
      await Assert.That(commits.CountFor(messageId)).IsEqualTo(1).Because("the row's completion is queued exactly once");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnAtMostOnceOccurrenceWhoseReceptorThrows_IsParked_AndIsNotRunAgainAsync(CancellationToken testToken) {
    // Unchanged by #3364: an at-most-once occurrence is never retried, so its failed stage is never invoked again.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the first test
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedonce", cancellationToken: cancellationToken);
    var truncator = new ScriptedTruncator(failures: int.MaxValue);
    var failures = new RecordingFailures(truncator);
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, truncator, out _, commits: null, failures);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      // A failed row that is not parked would be due again at once, so a retry would not wait out a backoff here.
      await _makeRetriesDueAtOnceAsync(database.ConnectionString, "wh_outbox", cancellationToken);

      step.Name = "scheduling an at-most-once prefix truncate and waiting for its occurrence's failure to be reported";
      var stream = (Guid)TrackedGuid.New();
      await host.Services.GetRequiredService<IScheduleManager>().CreateAsync(PrefixTruncateSchedule.Recurring(
        "hosted-at-most-once-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: false),
        TimeSpan.FromDays(3650), (Guid)TrackedGuid.New()) with {
        StartAt = _alreadyDue,
        DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce,
      }, cancellationToken);
      await failures.OccurrenceFailed.WaitAsync(cancellationToken);

      step.Name = "waiting for the queued writes to land";
      await host.Services.GetRequiredService<IQueuedWritesLandedSignal>().WaitForAllLandedAsync(cancellationToken);
      await Assert.That(await _scalarAsync(database.ConnectionString,
          "SELECT count(*) FROM wh_outbox WHERE message_id = @id AND scheduled_for = 'infinity'::timestamptz",
          truncator.OccurrenceId!.Value, cancellationToken))
        .IsEqualTo(1L).Because("an at-most-once occurrence that failed is parked for good, never offered again");

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(truncator.Calls).IsEqualTo(1).Because("an at-most-once occurrence runs its receptor once, failed or not");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  private static IHost _buildHost(
      string connectionString, IStreamPrefixTruncator truncator, out InMemoryWireTransport wire, RecordingCommits? commits,
      RecordingFailures? failures = null, RecordingCompletions? completions = null) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = connectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // Without a publish strategy a host's outbox drain is disabled; this is what a transport package registers.
    wire = builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic(TOPIC);
        r.Outbox.UseSharedTopic(TOPIC);
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    // The messages carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    builder.Services.Replace(ServiceDescriptor.Singleton(truncator));
    if (commits is not null) {
      // Every completion the inbox dispatch queues is recorded and handed on to the host's own commit worker.
      builder.Services.Replace(ServiceDescriptor.Singleton<IInboxHandlerCommitChannel>(sp => {
        commits.Inner = sp.GetRequiredService<InboxHandlerWorker>();
        return commits;
      }));
    }
    if (completions is not null) {
      // Every completion the outbox drain queues is handed to the host's own completion flush and then recorded.
      builder.Services.Replace(ServiceDescriptor.Singleton<IOutboxCompletionChannel>(sp => {
        completions.Inner = sp.GetRequiredService<OutboxCompletionFlushWorker>();
        return completions;
      }));
    }
    if (failures is not null) {
      // Every failure a worker reports is recorded and handed on to the host's own failure flush.
      builder.Services.Replace(ServiceDescriptor.Singleton<IFailureChannel>(sp => {
        failures.Inner = sp.GetRequiredService<FailureFlushWorker>();
        return failures;
      }));
    }
    return builder.Build();
  }

  /// <summary>
  /// Makes a failed row of <paramref name="table"/> due again the moment its failure is recorded, in this test's
  /// database only: the backoff the failure's write computes is replaced by the database's present time. A row parked
  /// for good (an at-most-once occurrence) is left parked.
  /// </summary>
  private static async Task _makeRetriesDueAtOnceAsync(string connectionString, string table, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = $"""
      CREATE OR REPLACE FUNCTION test_retry_due_at_once() RETURNS trigger AS $$
      BEGIN
        IF NEW.scheduled_for > now() AND NEW.scheduled_for < 'infinity'::timestamptz THEN
          NEW.scheduled_for := now();
        END IF;
        RETURN NEW;
      END;
      $$ LANGUAGE plpgsql;
      CREATE TRIGGER test_retry_due_at_once BEFORE UPDATE ON {table}
        FOR EACH ROW EXECUTE FUNCTION test_retry_due_at_once();
      """;
    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<long> _scalarAsync(string connectionString, string sql, Guid id, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue(nameof(id), id);
    return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <summary>
  /// Records each completion the inbox dispatch queues, by message, and hands it to the host's own commit worker: the
  /// signal for "this row's completion was queued", and the count of how many times it was.
  /// </summary>
  private sealed class RecordingCommits : IInboxHandlerCommitChannel {
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, int> _counts = [];
    private readonly Dictionary<Guid, TaskCompletionSource> _signals = [];

    public IInboxHandlerCommitChannel? Inner { get; set; }

    public Task For(Guid messageId) {
      lock (_lock) {
        return _signal(messageId).Task;
      }
    }

    public int CountFor(Guid messageId) {
      lock (_lock) {
        return _counts.GetValueOrDefault(messageId);
      }
    }

    public async ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      await Inner!.EnqueueAsync(request, cancellationToken);
      lock (_lock) {
        var id = request.InboxCompletion.MessageId;
        _counts[id] = _counts.GetValueOrDefault(id) + 1;
        _signal(id).TrySetResult();
      }
    }

    private TaskCompletionSource _signal(Guid messageId) {
      if (!_signals.TryGetValue(messageId, out var signal)) {
        signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _signals[messageId] = signal;
      }
      return signal;
    }
  }

  /// <summary>
  /// Records that the occurrence the truncator ran for was reported failed, and hands every failure to the host's own
  /// failure flush: the signal for "this occurrence's failure is on its way to its row".
  /// </summary>
  private sealed class RecordingFailures(ScriptedTruncator truncator) : IFailureChannel {
    private readonly TaskCompletionSource _occurrenceFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IFailureChannel? Inner { get; set; }

    public Task OccurrenceFailed => _occurrenceFailed.Task;

    public async ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      await Inner!.EnqueueAsync(category, failure, cancellationToken);
      // The receptor ran before its failure is reported, so the occurrence's id is known by now.
      if (category == WorkCategory.Outbox && failure.MessageId == truncator.OccurrenceId) {
        _occurrenceFailed.TrySetResult();
      }
    }
  }

  /// <summary>
  /// Records that the completion of the occurrence the truncator ran for was queued, after handing it to the host's own
  /// completion flush: the signal for "this row is done", and the count of how many times it was.
  /// </summary>
  private sealed class RecordingCompletions(ScriptedTruncator truncator) : IOutboxCompletionChannel {
    private readonly TaskCompletionSource _occurrenceCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;

    public IOutboxCompletionChannel? Inner { get; set; }

    public Task OccurrenceCompleted => _occurrenceCompleted.Task;

    public int Count => Volatile.Read(ref _count);

    public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) =>
      EnqueueAsync(outboxMessageId, sentWithoutPosition: false, cancellationToken);

    public async ValueTask EnqueueAsync(Guid outboxMessageId, bool sentWithoutPosition, CancellationToken cancellationToken = default) {
      await Inner!.EnqueueAsync(outboxMessageId, sentWithoutPosition, cancellationToken);
      // The receptor ran before the row can be completed, so the occurrence's id is known by now.
      if (outboxMessageId == truncator.OccurrenceId) {
        Interlocked.Increment(ref _count);
        _occurrenceCompleted.TrySetResult();
      }
    }
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Throws for its first <paramref name="failures"/> calls and succeeds after, recording the message each call ran for.</summary>
  private sealed class ScriptedTruncator(int failures) : IStreamPrefixTruncator {
    private readonly Lock _lock = new();
    private readonly List<Guid> _occurrences = [];

    public int Calls {
      get {
        lock (_lock) {
          return _occurrences.Count;
        }
      }
    }

    public int DistinctOccurrences {
      get {
        lock (_lock) {
          return _occurrences.Distinct().Count();
        }
      }
    }

    public Guid? OccurrenceId {
      get {
        lock (_lock) {
          return _occurrences.Count == 0 ? null : _occurrences[0];
        }
      }
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      int call;
      lock (_lock) {
        // The message the receptor is handling, as the receptor invoker published it to this flow.
        _occurrences.Add(MessageContextAccessor.CurrentContext?.MessageId.Value ?? Guid.Empty);
        call = _occurrences.Count;
      }
      return call <= failures
        ? throw new InvalidOperationException("the attempt fails")
        : Task.FromResult(new StreamTruncateResult("truncated", 0));
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }
}

/// <summary>The event <see cref="HostedAttributeFreeReceptor"/> handles; nothing else in this assembly does.</summary>
public sealed record HostedAttributeFreeReceived([property: StreamId] Guid Id) : IEvent;

/// <summary>
/// A receptor with no <c>[FireAt]</c>, discovered by this assembly's generator like any consumer's handler. It throws on
/// the first run for a message a test asked it to fail once, and counts its runs by the message it is handling.
/// </summary>
public sealed class HostedAttributeFreeReceptor : IReceptor<HostedAttributeFreeReceived> {
  private static readonly Lock _lock = new();
  private static readonly Dictionary<Guid, int> _runs = [];
  private static readonly HashSet<Guid> _failOnce = [];

  /// <summary>The first run for <paramref name="messageId"/> throws.</summary>
  public static void FailOnceFor(Guid messageId) {
    lock (_lock) {
      _failOnce.Add(messageId);
    }
  }

  /// <summary>How many times the receptor ran for <paramref name="messageId"/>.</summary>
  public static int RunsFor(Guid messageId) {
    lock (_lock) {
      return _runs.GetValueOrDefault(messageId);
    }
  }

  /// <inheritdoc />
  public ValueTask HandleAsync(HostedAttributeFreeReceived message, CancellationToken cancellationToken = default) {
    // The message the receptor is handling, as the receptor invoker published it to this flow.
    var messageId = MessageContextAccessor.CurrentContext?.MessageId.Value ?? Guid.Empty;
    lock (_lock) {
      _runs[messageId] = _runs.GetValueOrDefault(messageId) + 1;
      if (_failOnce.Remove(messageId)) {
        throw new InvalidOperationException("the attempt fails");
      }
    }
    return ValueTask.CompletedTask;
  }
}
