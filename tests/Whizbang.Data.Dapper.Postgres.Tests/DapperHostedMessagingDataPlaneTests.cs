// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;
using Dapper;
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
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3399: the messaging data plane of a hosted service registered with the Dapper driver and nothing more, with its real
/// workers: the claim loop, the outbox drain, the transport consumer, the inbox drain and dispatch, and the completion,
/// failure and handler-commit flushes, all over the Dapper coordinator. A fired schedule occurrence is an outbox row
/// whose publish fails and is retried, whose receptor throws and is recorded as failed (an at-most-once occurrence is
/// then parked), or which never publishes and is dead-lettered at its attempt cap; a message a peer service published is received into the inbox, claimed and
/// dispatched to its receptor; and two hosts of one service on one database publish an occurrence once.
/// </summary>
/// <remarks>
/// Every step waits on the exact transition's signal: the coordinator call that recorded a failure or completed a row,
/// the dead-letter store's move, the receptor being called. Where a running service would wait out a retry's backoff,
/// the test makes the row due on the database's clock, which is the clock the claim compares against, each time the
/// failure's flush has said it recorded the backoff. Nothing passes or fails on elapsed time.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <docs>data/drivers#the-messaging-data-plane-on-dapper</docs>
[Category("Integration")]
public class DapperHostedMessagingDataPlaneTests : PostgresTestBase {
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private const string OCCURRENCE_TYPE = nameof(ScheduledPrefixTruncate);

  [Test]
  [Timeout(300_000)]
  public async Task APublishThatFailsOnce_IsRetried_AndCompletedAsync(CancellationToken testToken) {
    var probes = new Probes(publishFailures: 1);
    await _runAsync([new HostPlan(SENDER, ConnectionString, probes)], async (running, wire, step, cancellationToken) => {
      _ = await _scheduleTruncateAsync(running[0], cancellationToken);

      step.Name = "waiting for the occurrence to be published, its retry made due each time a failure is recorded";
      await _untilAsync(probes.Published, probes, _outboxTimeArrivesAsync, cancellationToken);
      step.Name = "waiting for the published occurrence to be completed";
      await probes.OutboxCompleted.WaitAsync(cancellationToken);

      await Assert.That(probes.PublishFailures).IsEqualTo(1).Because("the transport refused the occurrence once");
      await Assert.That(probes.PublishSuccesses).IsGreaterThanOrEqualTo(1)
        .Because("the occurrence whose publish failed was published again and reached the transport");
    }, testToken);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnOccurrenceThatNeverPublishes_IsDeadLetteredAtItsAttemptCapAsync(CancellationToken testToken) {
    var probes = new Probes(publishFailures: int.MaxValue) { MaxOutboxAttempts = 1 };
    await _runAsync([new HostPlan(SENDER, ConnectionString, probes)], async (running, wire, step, cancellationToken) => {
      _ = await _scheduleTruncateAsync(running[0], cancellationToken);

      step.Name = "waiting for the dead-letter move, the retry made due each time a failure is recorded";
      var (DeadLetterId, SourceTable, SourceId, Reason) = await _untilAsync(probes.DeadLetters.FirstMove, probes, _outboxTimeArrivesAsync, cancellationToken);

      await Assert.That((SourceTable, Reason)).IsEqualTo((DeadLetterSourceTable.OUTBOX, MessageFailureReason.MaxAttemptsExceeded))
        .Because("a message past its attempt cap is dead-lettered instead of published again");
      await using var conn = new NpgsqlConnection(ConnectionString);
      var stored = await conn.QuerySingleAsync<(string SourceTable, int FailureReason, string ErrorText)>(
        "SELECT source_table, failure_reason, error_text FROM wh_dead_letters WHERE dead_letter_id = @id", new { id = DeadLetterId });
      await Assert.That(stored).IsEqualTo((DeadLetterSourceTable.OUTBOX, (int)MessageFailureReason.MaxAttemptsExceeded, Probes.PUBLISH_ERROR))
        .Because("the dead letter keeps the error the failed publish recorded");
      await Assert.That(await conn.ExecuteScalarAsync<int>(
          "SELECT count(*)::int FROM wh_outbox WHERE message_id = @id", new { id = SourceId })).IsEqualTo(0)
        .Because("a dead-lettered message leaves the outbox");
      await Assert.That(probes.PublishSuccesses).IsEqualTo(0).Because("the occurrence never reached the transport");
    }, testToken);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AMessageAPeerServicePublished_IsReceivedClaimedAndDispatchedToItsReceptorAsync(CancellationToken testToken) {
    var probes = new Probes();
    await _runAsync([new HostPlan(RECEIVER, ConnectionString, probes)], async (_, wire, step, cancellationToken) => {
      step.Name = "a peer service publishing a message, and waiting for the receptor to be called";
      var stream = await _publishTruncateFromAPeerAsync(wire, cancellationToken);
      var received = await probes.Truncator.NextCallAsync(cancellationToken);
      step.Name = "waiting for the handled message's commit";
      await probes.HandlerCommitted.WaitAsync(cancellationToken);

      await Assert.That(received).IsEqualTo((stream, 7L, Disposition.Archive))
        .Because("a message from the transport is stored in the inbox, claimed, fetched and dispatched to its receptor");
      await using var conn = new NpgsqlConnection(ConnectionString);
      await Assert.That(await conn.ExecuteScalarAsync<int>(
          "SELECT count(*)::int FROM wh_inbox_state WHERE processed_at IS NULL AND instance_id IS NOT NULL")).IsEqualTo(0)
        .Because("the handled message is no longer leased and pending in the inbox");
      await Assert.That(probes.Truncator.Calls).IsEqualTo(1).Because("a handled message is dispatched once");
    }, testToken);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnAtMostOnceOccurrenceWhoseReceptorThrows_IsParkedWithItsFailureRecordedAsync(CancellationToken testToken) {
    var probes = new Probes();
    probes.Truncator.FailNext(1);
    await _runAsync([new HostPlan(SENDER, ConnectionString, probes)], async (running, wire, step, cancellationToken) => {
      var stream = await _scheduleTruncateAsync(running[0], cancellationToken, ScheduleDeliveryGuarantee.AtMostOnce);

      step.Name = "waiting for the receptor's call, which throws";
      var called = await probes.Truncator.NextCallAsync(cancellationToken);
      step.Name = "waiting for the receptor's failure to be recorded";
      var category = await probes.Failures.Reader.ReadAsync(cancellationToken);

      await Assert.That(called).IsEqualTo((stream, 7L, Disposition.Archive));
      await Assert.That(category).IsEqualTo(WorkCategory.Outbox)
        .Because("an occurrence is delivered by the outbox drain, so its receptor's failure is reported against its outbox row");
      await using var conn = new NpgsqlConnection(ConnectionString);
      // What the failure's report wrote, read after the report returned. An at-most-once occurrence is never offered
      // again, so the row stays as the report left it.
      var (Failed, Leased, Parked, Pending, Error) = await conn.QuerySingleAsync<(bool Failed, bool Leased, bool Parked, bool Pending, string Error)>("""
        SELECT (status & 32768) <> 0, instance_id IS NOT NULL, scheduled_for = 'infinity', processed_at IS NULL, error
        FROM wh_outbox WHERE message_type LIKE '%' || @type || '%'
        """, new { type = OCCURRENCE_TYPE });
      await Assert.That((Failed, Leased, Parked, Pending)).IsEqualTo((true, false, true, true))
        .Because("a failed at-most-once occurrence is marked failed, released and parked: it is never delivered twice");
      await Assert.That(Error).Contains(Probes.RECEPTOR_ERROR).Because("the row records what the receptor threw");
      var (RunStatus, RunError) = await conn.QuerySingleAsync<(int RunStatus, string RunError)>(
        "SELECT status::int, error_message FROM wh_schedule_runs");
      await Assert.That(RunStatus).IsEqualTo((int)ScheduleRunStatus.Failed)
        .Because("the occurrence's one row, written when it fired, is the one that says it failed (#3406)");
      await Assert.That(RunError).Contains(Probes.RECEPTOR_ERROR).Because("the schedule's run history records the failed run");
      await Assert.That(probes.Truncator.Calls).IsEqualTo(1).Because("the receptor ran once");
    }, testToken);
  }

  [Test]
  [Timeout(300_000)]
  public async Task TwoHostsOfOneServiceOnOneDatabase_PublishAnOccurrenceOnceAsync(CancellationToken testToken) {
    var probes = new Probes();
    await _runAsync([new HostPlan(SENDER, ConnectionString, probes), new HostPlan(SENDER, ConnectionString, probes)],
      async (running, wire, step, cancellationToken) => {
        var stream = await _scheduleTruncateAsync(running[0], cancellationToken);

        step.Name = "waiting for the occurrence to be published";
        await probes.Published.WaitAsync(cancellationToken);
        step.Name = "waiting for the published occurrence to be completed";
        await probes.OutboxCompleted.WaitAsync(cancellationToken);
        step.Name = "stopping both hosts";
        foreach (var host in running) {
          await host.StopAsync(cancellationToken);
        }

        await Assert.That(probes.PublishSuccesses).IsEqualTo(1)
          .Because("two hosts claiming the same outbox lease the occurrence's row to one of them, which publishes it once");
        await Assert.That(probes.Truncator.Calls).IsEqualTo(1).Because("the occurrence reached the sending service's receptor once");
        await Assert.That(await probes.Truncator.NextCallAsync(cancellationToken)).IsEqualTo((stream, 7L, Disposition.Archive));
      }, testToken);
  }

  // ----- the hosts, as a deployed service registers them, and the probes the tests wait on -----

  private const string SENDER = "plane-sender";
  private const string RECEIVER = "plane-receiver";

  /// <summary>A host to run: its service name, its database and the probes it reports to.</summary>
  private sealed record HostPlan(string Service, string ConnectionString, Probes Probes);

  /// <summary>
  /// Waits for <paramref name="outcome"/>, and each time a failure is recorded before it, lets the retry's backoff pass
  /// (<paramref name="timeArrives"/>), as waiting it out would. Every recorded backoff is followed by its time arriving,
  /// so the outcome does not depend on how many failures the pipeline records on the way.
  /// </summary>
  private static async Task<T> _untilAsync<T>(Task<T> outcome, Probes probes, Func<Task> timeArrives, CancellationToken cancellationToken) {
    while (true) {
      var failure = probes.Failures.Reader.WaitToReadAsync(cancellationToken).AsTask();
      if (await Task.WhenAny(outcome, failure) == outcome) {
        return await outcome;
      }
      _ = await failure;
      while (probes.Failures.Reader.TryRead(out _)) {
        // Every failure recorded so far is answered by the one update below.
      }
      await timeArrives();
    }
  }

  private static async Task _untilAsync(Task outcome, Probes probes, Func<Task> timeArrives, CancellationToken cancellationToken) =>
    _ = await _untilAsync(_asResult(outcome), probes, timeArrives, cancellationToken);

  private static async Task<bool> _asResult(Task task) {
    await task;
    return true;
  }

  private static async Task _runAsync(
      IReadOnlyList<HostPlan> plans,
      Func<IReadOnlyList<IHost>, Whizbang.Testing.MultiService.InMemoryWireTransport, Step, CancellationToken, Task> test,
      CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "preparing the database" };
    var running = new List<IHost>();
    try {
      // Another test fixture in this assembly declares a perspective whose DDL expects pgvector.
      await using (var setup = new NpgsqlConnection(plans[0].ConnectionString)) {
        await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector;");
      }

      step.Name = "starting the hosts";
      // One wire for every host of the test, as the services of a system share a broker.
      var wire = new Whizbang.Testing.MultiService.InMemoryWireTransport(JsonContextRegistry.CreateCombinedOptions());
      foreach (var plan in plans) {
        var host = _buildHost(plan, wire);
        running.Add(host);
        await host.StartAsync(cancellationToken);
        await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      }

      await test(running, wire, step, cancellationToken);

      step.Name = "stopping the hosts";
      foreach (var host in running) {
        await host.StopAsync(cancellationToken);
      }
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      foreach (var host in running) {
        host.Dispose();
      }
      NpgsqlConnection.ClearAllPools();
    }
  }

  /// <summary>
  /// What a broker delivers when another service sends this one a message: an envelope on the shared wire, addressed to
  /// no service in particular, that the host's transport consumer receives. Returns the stream the message names.
  /// </summary>
  private static async Task<Guid> _publishTruncateFromAPeerAsync(
      Whizbang.Testing.MultiService.InMemoryWireTransport wire, CancellationToken cancellationToken) {
    var stream = (Guid)TrackedGuid.New();
    var json = JsonContextRegistry.CreateCombinedOptions();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(TrackedGuid.New()),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Hops = [],
      Payload = JsonSerializer.SerializeToElement(
        new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: true), json.GetTypeInfo(typeof(ScheduledPrefixTruncate))),
    };
    await wire.PublishAsync(
      envelope, new TransportDestination("inbox"),
      EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(ScheduledPrefixTruncate))), cancellationToken: cancellationToken);
    return stream;
  }

  private static async Task<Guid> _scheduleTruncateAsync(
      IHost host, CancellationToken cancellationToken, ScheduleDeliveryGuarantee guarantee = ScheduleDeliveryGuarantee.AtLeastOnce) {
    var stream = (Guid)TrackedGuid.New();
    await host.Services.GetRequiredService<IScheduleManager>().CreateAsync(PrefixTruncateSchedule.Recurring(
      "plane-truncate-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: true),
      TimeSpan.FromDays(3650), (Guid)TrackedGuid.New()) with { StartAt = _alreadyDue, DeliveryGuarantee = guarantee }, cancellationToken);
    return stream;
  }

  /// <summary>The retry's backoff has passed: every held-back outbox row is due on the database's clock.</summary>
  private async Task _outboxTimeArrivesAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    _ = await conn.ExecuteAsync(
      "UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE scheduled_for > NOW() AND scheduled_for < 'infinity'");
  }

  private static IHost _buildHost(HostPlan plan, Whizbang.Testing.MultiService.InMemoryWireTransport wire) {
    var probes = plan.Probes;
    var connectionString = plan.ConnectionString;
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:ServiceName"] = plan.Service });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    if (probes.MaxOutboxAttempts is { } cap) {
      builder.Services.Configure<OutboxDrainWorkerOptions>(o => o.MaxOutboxAttempts = cap);
    }
    // What a transport package registers, over the in-memory wire, with a publish strategy the test can make fail.
    Whizbang.Core.OperatingMode.TransportRegistration.AddWhizbangTransport(builder.Services, _ => wire);
    builder.Services.AddSingleton<ITransportReadinessCheck>(new DefaultTransportReadinessCheck());
    builder.Services.AddSingleton<IMessagePublishStrategy>(sp => new FailingPublishStrategy(
      new TransportPublishStrategy(sp.GetRequiredService<ITransport>(), sp.GetRequiredService<ITransportReadinessCheck>(), sp.GetRequiredService<ILoggerFactory>()),
      probes));
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .AddTransportConsumer();
    // The driver, and nothing else: what these tests are about.
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    builder.Services.AddWhizbangPostgres(
      connectionString, jsonOptions, initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    // The driver's own coordinator and dead-letter store, saying when the calls the test waits on have returned.
    builder.Services.Replace(ServiceDescriptor.Singleton<IWorkCoordinator>(sp => new SignalingCoordinator(
      connectionString, jsonOptions, probes, sp.GetService<PartitionTenures>())));
    builder.Services.Replace(ServiceDescriptor.Singleton<IDeadLetterStore>(probes.DeadLetters.Over(new DapperDeadLetterStore(connectionString))));
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    // What the built-in receptor calls, recorded: the truncate itself is tested where it lives.
    builder.Services.Replace(ServiceDescriptor.Singleton<IStreamPrefixTruncator>(probes.Truncator));
    return builder.Build();
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>What a test makes fail on one host, and the signals it waits on.</summary>
  /// <param name="publishFailures">How many publishes of the occurrence fail before one is let through.</param>
  private sealed class Probes(int publishFailures = 0) {
    public const string PUBLISH_ERROR = "the transport refused the publish";
    public const string RECEPTOR_ERROR = "the truncator failed, as the test asked";
    private int _publishFailuresLeft = publishFailures;
    private int _publishFailures;
    private int _publishSuccesses;
    private volatile object? _occurrenceId;
    private readonly TaskCompletionSource _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _outboxCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _handlerCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The host's outbox attempt cap; null keeps the default.</summary>
    public int? MaxOutboxAttempts { get; init; }

    public RecordingTruncator Truncator { get; } = new();

    public RecordingDeadLetters DeadLetters { get; } = new();

    /// <summary>Each failure the test caused that the coordinator recorded, written once the report has returned.</summary>
    public Channel<WorkCategory> Failures { get; } = Channel.CreateUnbounded<WorkCategory>();

    /// <summary>How many publishes of the occurrence the test made fail.</summary>
    public int PublishFailures => Volatile.Read(ref _publishFailures);

    /// <summary>How many publishes of the occurrence reached the transport.</summary>
    public int PublishSuccesses => Volatile.Read(ref _publishSuccesses);

    /// <summary>Completed once the occurrence has reached the transport.</summary>
    public Task Published => _published.Task;

    /// <summary>Completed once the coordinator has completed the occurrence's outbox row.</summary>
    public Task OutboxCompleted => _outboxCompleted.Task;

    /// <summary>Completed once a commit of the occurrence's handling has returned.</summary>
    public Task HandlerCommitted => _handlerCommitted.Task;

    /// <summary>Notes a publish of the occurrence and says whether it is to fail.</summary>
    public bool ShouldFailPublish(Guid messageId) {
      _occurrenceId = messageId;
      // int.MaxValue never runs out within a test, so the decrement is all the bookkeeping there is.
      var fail = Interlocked.Decrement(ref _publishFailuresLeft) >= 0;
      if (fail) {
        Interlocked.Increment(ref _publishFailures);
      }
      return fail;
    }

    public void OnPublished(bool success) {
      if (success) {
        Interlocked.Increment(ref _publishSuccesses);
        _published.TrySetResult();
      }
    }

    public void OnFailuresRecorded(WorkCategory category, IReadOnlyList<MessageFailure> failures) {
      if (failures.Any(f => f.Error.Contains(PUBLISH_ERROR, StringComparison.Ordinal) || f.Error.Contains(RECEPTOR_ERROR, StringComparison.Ordinal))) {
        Failures.Writer.TryWrite(category);
      }
    }

    public void OnOutboxCompleted(IReadOnlyList<Guid> ids) {
      if (_occurrenceId is Guid occurrence && ids.Contains(occurrence)) {
        _outboxCompleted.TrySetResult();
      }
    }

    public void OnHandlerCommitted(IEnumerable<string?> messageTypes) {
      if (messageTypes.Any(t => t?.Contains(OCCURRENCE_TYPE, StringComparison.Ordinal) == true)) {
        _handlerCommitted.TrySetResult();
      }
    }
  }

  /// <summary>The transport's publish strategy, failing the occurrence's publish while the test says so.</summary>
  private sealed class FailingPublishStrategy(IMessagePublishStrategy inner, Probes probes) : IMessagePublishStrategy {
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => inner.IsReadyAsync(cancellationToken);

    // One message at a time, so each publish of the occurrence is counted and failed on its own.
    public bool SupportsBulkPublish => false;

    public async Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) {
      if (!work.MessageType.Contains(OCCURRENCE_TYPE, StringComparison.Ordinal)) {
        return await inner.PublishAsync(work, cancellationToken);
      }
      if (probes.ShouldFailPublish(work.MessageId)) {
        return new MessagePublishResult {
          MessageId = work.MessageId,
          Success = false,
          CompletedStatus = work.Status,
          Error = Probes.PUBLISH_ERROR,
          Reason = MessageFailureReason.TransportException,
        };
      }
      var result = await inner.PublishAsync(work, cancellationToken);
      probes.OnPublished(result.Success);
      return result;
    }
  }

  /// <summary>
  /// The Dapper coordinator, saying when a failure report, an outbox completion and a handler's commit have returned. It
  /// re-implements only those interface members; every other call, the claim among them, is the driver's own.
  /// </summary>
  private sealed class SignalingCoordinator(
      string connectionString, JsonSerializerOptions jsonOptions, Probes probes, PartitionTenures? tenures)
    : DapperWorkCoordinator(connectionString, jsonOptions, tenures: tenures), IWorkCoordinator {
    async Task IWorkCoordinator.ReportFailuresAsync(
        WorkCategory category, IReadOnlyList<MessageFailure> failures, CancellationToken cancellationToken) {
      await ReportFailuresAsync(category, failures, cancellationToken);
      probes.OnFailuresRecorded(category, failures);
    }

    // The overload the completion flush calls: the one that carries what became of each schedule occurrence (#3406).
    async Task<int> IWorkCoordinator.CompleteOutboxPublishedAsync(
        IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs, IReadOnlyList<Guid>? sentWithoutPosition,
        IReadOnlyList<OccurrenceOutcome>? occurrenceOutcomes, bool debugMode, CancellationToken cancellationToken) {
      var completed = await CompleteOutboxPublishedAsync(ids, epochs, sentWithoutPosition, occurrenceOutcomes, debugMode, cancellationToken);
      probes.OnOutboxCompleted(ids);
      return completed;
    }

    async Task IWorkCoordinator.CommitHandlerResultAsync(HandlerCommitRequest request, CancellationToken cancellationToken) {
      await CommitHandlerResultAsync(request, cancellationToken);
      probes.OnHandlerCommitted([request.MessageType]);
    }

    async Task<IReadOnlyList<HandlerBatchResult>> IWorkCoordinator.CommitHandlerBatchAsync(
        IReadOnlyList<HandlerCommitRequest> requests, CancellationToken cancellationToken) {
      var results = await CommitHandlerBatchAsync(requests, cancellationToken);
      probes.OnHandlerCommitted(requests.Select(r => r.MessageType));
      return results;
    }
  }

  /// <summary>The driver's dead-letter store, recording the first move it made.</summary>
  private sealed class RecordingDeadLetters : IDeadLetterStore {
    private IDeadLetterStore? _inner;
    private readonly TaskCompletionSource<(Guid DeadLetterId, string SourceTable, Guid SourceId, MessageFailureReason Reason)> _first =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<(Guid DeadLetterId, string SourceTable, Guid SourceId, MessageFailureReason Reason)> FirstMove => _first.Task;

    public RecordingDeadLetters Over(IDeadLetterStore inner) {
      _inner = inner;
      return this;
    }

    public async Task<Guid?> MoveAsync(
        Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason, string? errorText, Guid instanceId,
        string generation, CancellationToken ct = default) {
      var moved = await _inner!.MoveAsync(deadLetterId, sourceTable, sourceId, failureReason, errorText, instanceId, generation, ct);
      if (moved is { } id) {
        _first.TrySetResult((id, sourceTable, sourceId, failureReason));
      }
      return moved;
    }
  }

  /// <summary>Records every truncate it is asked for, failing the first ones while the test says so.</summary>
  private sealed class RecordingTruncator : IStreamPrefixTruncator {
    private readonly Channel<(Guid Stream, long Through, Disposition Disposition)> _calls =
      Channel.CreateUnbounded<(Guid, long, Disposition)>();
    private int _count;
    private int _failuresLeft;

    /// <summary>Makes the next <paramref name="calls"/> calls throw.</summary>
    public void FailNext(int calls) => Volatile.Write(ref _failuresLeft, calls);

    public int Calls => Volatile.Read(ref _count);

    public ValueTask<(Guid Stream, long Through, Disposition Disposition)> NextCallAsync(CancellationToken cancellationToken) =>
      _calls.Reader.ReadAsync(cancellationToken);

    public async Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _count);
      await _calls.Writer.WriteAsync((streamId, throughVersion, disposition), cancellationToken);
      return Interlocked.Decrement(ref _failuresLeft) >= 0
        ? throw new InvalidOperationException(Probes.RECEPTOR_ERROR)
        : new StreamTruncateResult("truncated", 0);
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }
}
