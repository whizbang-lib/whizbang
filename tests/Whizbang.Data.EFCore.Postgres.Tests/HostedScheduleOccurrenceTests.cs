// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3018: an occurrence the temporal engine fires reaches its built-in receptor through a service started the way a
/// consumer starts it. The host's own schedule worker claims the due schedule, the occurrence goes through the outbox,
/// and the outbox drain hands it to the receptor the driver registered: a scheduled prefix truncate calls the stream
/// truncator with the occurrence's values, and a scheduled integrity check runs the check it names. Nothing here calls
/// the claim or a receptor. Each schedule's first fire is already past on the database's clock, so it is due the moment
/// it is stored, and the test waits on the truncator and the runner being called, never on time.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxLifecycleReach.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ScheduledPrefixTruncateReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
/// <docs>fundamentals/temporal/temporal-engine#a-host-with-no-transport</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedScheduleOccurrenceTests {
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task AScheduledPrefixTruncate_AndAScheduledIntegrityCheck_AreDeliveredByTheHostedPipelineAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedocc", cancellationToken: cancellationToken);
    var truncator = new RecordingTruncator();
    var runner = new RecordingSweepRunner();
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, truncator, runner);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var authority = (Guid)TrackedGuid.New();
      var stream = (Guid)TrackedGuid.New();

      step.Name = "scheduling a prefix truncate and waiting for the truncator to be called";
      await schedules.CreateAsync(PrefixTruncateSchedule.Recurring(
        "hosted-truncate-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: true),
        TimeSpan.FromDays(3650), authority) with { StartAt = _alreadyDue }, cancellationToken);
      var truncated = await truncator.Called.Task.WaitAsync(cancellationToken);

      step.Name = "scheduling an integrity check and waiting for the runner to be called";
      await schedules.CreateAsync(new ScheduleDefinition {
        Key = "hosted-check-" + stream.ToString("N"),
        StreamId = (Guid)TrackedGuid.New(),
        Kind = RecurrenceKind.OneShot,
        StartAt = _alreadyDue,
        EventType = TypeNameFormatter.Format(typeof(ScheduledIntegritySweep)),
        EventDataJson = JsonSerializer.Serialize(new ScheduledIntegritySweep { Check = IntegrityCheck.SealRecheck },
          JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledIntegritySweep))),
        AuthorityPrincipalId = authority,
      }, cancellationToken);
      var check = await runner.Called.Task.WaitAsync(cancellationToken);

      await Assert.That(truncated).IsEqualTo((stream, 7L, Disposition.Archive))
        .Because("the occurrence's stream, cut and disposition reach the truncator as scheduled");
      await Assert.That(check).IsEqualTo(IntegrityCheck.SealRecheck).Because("the scheduled check is the one that runs");
      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      Npgsql.NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// #3398: a consumer's own scheduled message reaches the receptor the consumer wrote for it with no <c>[FireAt]</c>.
  /// The receptor is discovered by the source generator, which registers it at the default stages and at no outbox
  /// stage; the outbox drain hands the fired occurrence to it all the same. The schedule's first fire is long past, so
  /// it is due on the database's clock the moment it is stored, and the test waits on the receptor being called.
  /// </summary>
  [Test]
  [Timeout(300_000)]
  public async Task AConsumersScheduledMessage_ReachesItsReceptorThatHasNoFireAt_OnceAsync(CancellationToken testToken) {
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only, as in the test above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedoccdef", cancellationToken: cancellationToken);
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, new RecordingTruncator(), new RecordingSweepRunner());
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var digest = (Guid)TrackedGuid.New();
      var received = ScheduledByAConsumer.DigestProbe.Expect(digest);

      step.Name = "scheduling the consumer's message and waiting for its receptor to be called";
      await schedules.CreateAsync(new ScheduleDefinition {
        Key = "hosted-digest-" + digest.ToString("N"),
        StreamId = (Guid)TrackedGuid.New(),
        Kind = RecurrenceKind.OneShot,
        StartAt = _alreadyDue,
        EventType = TypeNameFormatter.Format(typeof(ScheduledByAConsumer.DigestDue)),
        EventDataJson = JsonSerializer.Serialize(new ScheduledByAConsumer.DigestDue(digest),
          JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledByAConsumer.DigestDue))),
        AuthorityPrincipalId = (Guid)TrackedGuid.New(),
      }, cancellationToken);
      await received.Task.WaitAsync(cancellationToken);

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(ScheduledByAConsumer.DigestProbe.CountFor(digest)).IsEqualTo(1)
        .Because("the occurrence reaches the attribute-free receptor, and once: it is registered at two stages and is one receptor");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      Npgsql.NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// #3408: a host with no transport delivers its schedule occurrences. This host registers no transport package and no
  /// stand-in for one, so it gets the publish strategy that reports itself unconfigured, as a single service or a
  /// worker-only process does. Its schedule fires into the outbox, and the outbox drain, which is the occurrence's only
  /// delivery, hands it to the consumer's receptor all the same. The test waits on the receptor being called.
  /// </summary>
  [Test]
  [Timeout(300_000)]
  public async Task AHostWithNoTransport_DeliversItsScheduledMessageToItsReceptor_OnceAsync(CancellationToken testToken) {
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only, as in the tests above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the database" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedoccnotx", cancellationToken: cancellationToken);
    try {
      step.Name = "starting the host";
      using var host = _buildHost(database.ConnectionString, new RecordingTruncator(), new RecordingSweepRunner(), withTransport: false);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      await Assert.That(host.Services.GetRequiredService<IMessagePublishStrategy>().IsConfigured).IsFalse()
        .Because("the host under test has no transport: nothing registered a publish strategy over one");
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var digest = (Guid)TrackedGuid.New();
      var received = ScheduledByAConsumer.DigestProbe.Expect(digest);

      step.Name = "scheduling the consumer's message and waiting for its receptor to be called";
      await schedules.CreateAsync(new ScheduleDefinition {
        Key = "hosted-digest-" + digest.ToString("N"),
        StreamId = (Guid)TrackedGuid.New(),
        Kind = RecurrenceKind.OneShot,
        StartAt = _alreadyDue,
        EventType = TypeNameFormatter.Format(typeof(ScheduledByAConsumer.DigestDue)),
        EventDataJson = JsonSerializer.Serialize(new ScheduledByAConsumer.DigestDue(digest),
          JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledByAConsumer.DigestDue))),
        AuthorityPrincipalId = (Guid)TrackedGuid.New(),
      }, cancellationToken);
      await received.Task.WaitAsync(cancellationToken);

      step.Name = "stopping the host";
      await host.StopAsync(cancellationToken);
      await Assert.That(ScheduledByAConsumer.DigestProbe.CountFor(digest)).IsEqualTo(1)
        .Because("the occurrence needs no transport, and reaches its receptor once");
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      Npgsql.NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>
  /// #3408: on a host with no transport, a row that needs one is left by the outbox drain as it is, however often the
  /// claim leases it and the drain sees it, and a schedule occurrence on another stream is delivered all the same. The
  /// application sends an ordinary event, which is stored in the outbox with a destination. Each round the row's lease
  /// is made to expire on the database's clock, a schedule is fired, and the test waits for the claim to lease the row
  /// again, for the drain to say it left it, and for the schedule's occurrence to reach its receptor. The service's
  /// attempt limit is two, so the row is claimed more often than a row may be attempted: it is still pending, with no
  /// failure recorded and no dead letter.
  /// </summary>
  /// <remarks>
  /// What the claim does to the row is asserted as it is, not as a goal: each claim of the row leases it and counts an
  /// attempt, on a host with a transport or without, so the count grows by one each time its lease runs out. The drain
  /// reads the count of no row it leaves, which is why the limit does not apply.
  /// </remarks>
  [Test]
  [Timeout(300_000)]
  public async Task AHostWithNoTransport_LeavesARowThatNeedsOne_Pending_HoweverOftenItIsClaimed_AndDeliversItsOccurrencesAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hostedoccleft", TemporalHostSetup.NoTransport,
      new Dictionary<string, string?> { ["Whizbang:Workers:OutboxDrain:MaxOutboxAttempts"] = "2" },
      async (engine, cancellationToken) => {
        const int ROUNDS = 4;
        await Assert.That(engine.PublishStrategy.IsConfigured).IsFalse()
          .Because("the host under test has no transport: nothing registered a publish strategy over one");
        var stream = (Guid)TrackedGuid.New();

        engine.Step("sending a message that needs a transport and waiting for the drain to leave it");
        _ = await engine.Dispatcher.PublishAsync(new HostedTemporalOccurrence(stream, NEEDS_A_TRANSPORT));
        await engine.WhenAsync("waiting for the drain to leave the message that needs a transport",
          () => Task.FromResult(engine.LeftForATransport > 0), cancellationToken);
        var observed = new List<string> { await _leftRowAsync(engine, stream, cancellationToken) };

        for (var round = 1; round <= ROUNDS; round++) {
          await Assert.That(await engine.ExecuteAsync(
            "UPDATE wh_outbox SET lease_expiry = NOW() - INTERVAL '1 second' WHERE stream_id = $1 AND instance_id IS NOT NULL",
            cancellationToken, stream)).IsEqualTo(1).Because("the row is leased, and its lease is made to expire on the database's clock");
          var left = engine.LeftForATransport;
          // A schedule on a stream of its own: its fire wakes the claim, and its occurrence must reach the receptor.
          await engine.SentinelAsync(cancellationToken);
          await engine.WhenAsync($"waiting for the claim to lease the row again and the drain to leave it, round {round}", async () =>
            engine.LeftForATransport > left
            && await engine.ScalarAsync<bool>(
              "SELECT instance_id IS NOT NULL AND lease_expiry > NOW() FROM wh_outbox WHERE stream_id = $1", cancellationToken, stream),
            cancellationToken);
          observed.Add(await _leftRowAsync(engine, stream, cancellationToken));
        }

        await Assert.That(string.Join(Environment.NewLine, observed))
          .IsEqualTo(string.Join(Environment.NewLine, Enumerable.Range(1, ROUNDS + 1).Select(_leftRow)))
          .Because("the row is left as it was stored: pending, not failed, with no error and no retry time; each claim leases it and counts an attempt, and nothing else of it moves");
        await Assert.That(await engine.ScalarAsync<long>("SELECT count(*) FROM wh_dead_letters", cancellationToken)).IsEqualTo(0L)
          .Because("a row left for a transport is not dead-lettered, although it was claimed more often than the attempt limit");
        await Assert.That(engine.Probe.CallsOf(NEEDS_A_TRANSPORT)).IsEmpty()
          .Because("the row is not handed to a receptor at an outbox stage: nothing of it is read");
        const string RUNS = "SELECT coalesce(string_agg(status::text, ',' ORDER BY run_id), 'none') FROM wh_schedule_runs";
        await engine.WhenAsync("waiting for the last occurrence's completion to land",
          async () => !(await engine.ScalarAsync<string>(RUNS, cancellationToken)).Contains('0', StringComparison.Ordinal), cancellationToken);
        await Assert.That(await engine.ScalarAsync<string>(RUNS, cancellationToken)).IsEqualTo("4,4,4,4")
          .Because("each round's schedule occurrence, on a stream of its own, was delivered and its run says so");
        await Assert.That(await engine.ScalarAsync<long>(
          "SELECT count(*) FROM wh_outbox WHERE stream_id <> $1", cancellationToken, stream)).IsEqualTo(0L)
          .Because("the delivered occurrences are completed and gone; only the row that needs a transport is left");
      }, testToken);

  private const string NEEDS_A_TRANSPORT = "needs-a-transport";

  // The row as each read of it must find it: after the claim that followed its store, and after each claim that leased
  // it again once its lease had run out.
  private static string _leftRow(int claims) =>
    $"attempts={claims} leased=true pending=true failed=false error=none due=now needs-a-transport=true occurrence=false";

  // The row of the message that needs a transport, as the database holds it.
  private static Task<string> _leftRowAsync(TemporalEngineHost engine, Guid stream, CancellationToken cancellationToken) =>
    engine.ScalarAsync<string>("""
      SELECT 'attempts=' || attempts::text
          || ' leased=' || (instance_id IS NOT NULL AND lease_expiry > NOW())::text
          || ' pending=' || (processed_at IS NULL AND published_at IS NULL)::text
          || ' failed=' || ((status & 32768) <> 0)::text
          || ' error=' || coalesce(error, 'none')
          || ' due=' || coalesce(scheduled_for::text, 'now')
          || ' needs-a-transport=' || (coalesce(destination, '') <> '')::text
          || ' occurrence=' || (metadata->>'scheduleId' IS NOT NULL)::text
      FROM wh_outbox WHERE stream_id = $1
      """, cancellationToken, stream);

  private static IHost _buildHost(
      string connectionString, IStreamPrefixTruncator truncator, IIntegritySweepRunner runner, bool withTransport = true) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = connectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    if (withTransport) {
      // What a transport package registers. Without it the host's outbox drain sends nothing (#3408).
      builder.Services.AddDrainingInMemoryOutbox();
    }
    var whizbang = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    if (withTransport) {
      _ = whizbang.AddTransportConsumer();
    }
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    // What the built-in receptors call, recorded: the truncate and the checks themselves are tested where they live.
    builder.Services.Replace(ServiceDescriptor.Singleton(truncator));
    builder.Services.Replace(ServiceDescriptor.Singleton(runner));
    return builder.Build();
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Records the first truncate it is asked for.</summary>
  private sealed class RecordingTruncator : IStreamPrefixTruncator {
    public TaskCompletionSource<(Guid Stream, long Through, Disposition Disposition)> Called { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      Called.TrySetResult((streamId, throughVersion, disposition));
      return Task.FromResult(new StreamTruncateResult("truncated", 0));
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }

  /// <summary>Records the first check it is asked to run.</summary>
  private sealed class RecordingSweepRunner : IIntegritySweepRunner {
    public TaskCompletionSource<IntegrityCheck> Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task RunSweepOnceAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RunCheckOnceAsync(IntegrityCheck check, CancellationToken cancellationToken) {
      // The host's own integrity work may run a check of its own; the scheduled one is the seal recheck.
      if (check == IntegrityCheck.SealRecheck) {
        Called.TrySetResult(check);
      }
      return Task.CompletedTask;
    }
  }
}

/// <summary>
/// What a consumer writes to act on a schedule of its own (#3398): a message and a receptor for it, with no attribute.
/// </summary>
public static class ScheduledByAConsumer {
  /// <summary>The scheduled message.</summary>
  public sealed record DigestDue([property: StreamId] Guid DigestId) : IEvent;

  /// <summary>The receptor, with no <c>[FireAt]</c>: the source generator registers it at the default stages.</summary>
  public sealed class DigestDueReceptor : IReceptor<DigestDue> {
    /// <inheritdoc />
    public ValueTask HandleAsync(DigestDue message, CancellationToken cancellationToken = default) {
      DigestProbe.Handled(message.DigestId);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>The signal and the count of the receptor's calls, per digest.</summary>
  public static class DigestProbe {
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> _signals = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _counts = new();

    /// <summary>The signal completed when the receptor is called for <paramref name="digestId"/>.</summary>
    public static TaskCompletionSource Expect(Guid digestId) =>
      _signals.GetOrAdd(digestId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>Records one call.</summary>
    public static void Handled(Guid digestId) {
      _counts.AddOrUpdate(digestId, 1, static (_, n) => n + 1);
      Expect(digestId).TrySetResult();
    }

    /// <summary>How many times the receptor was called for <paramref name="digestId"/>.</summary>
    public static int CountFor(Guid digestId) => _counts.TryGetValue(digestId, out var n) ? n : 0;
  }
}
