// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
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
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A scheduled erasure through a service started the way a consumer starts it (#3009): the host's own schedule worker
/// claims the due schedule, the occurrence goes through the outbox, the built-in receptor (registered by the driver, with
/// nothing registered by hand) receives it from the hosted pipeline, and the subject's keys are destroyed, recorded as
/// scheduled. Nothing here calls the claim, the receptor or the eraser.
/// </summary>
/// <remarks>
/// The temporal engine decides what is due on the database's clock, so the test does not move it: the scheduler runs on
/// a clock of the test's, set where its future is already the database's past. The schedule is therefore due the moment
/// it is stored, and the test waits on the erasure itself, never on time.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ScheduledSubjectErasureReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
[Category("Integration")]
[Category("Postgres")]
public class HostedScheduledErasureTests {
  private const string SHARED_TOPIC = "inbox";

  /// <summary>The scheduler's clock: thirty days after it is still long before the database's now.</summary>
  private static readonly DateTimeOffset _serviceNow = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task TheHostsScheduleWorker_FiresTheOccurrence_ThePipelineDeliversIt_AndTheSubjectIsErasedAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: every step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step and what the database holds.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the databases" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var service = await PerTestDatabaseFactory.CreateAsync("hosted", cancellationToken: cancellationToken);
    var keys = await PerTestDatabaseFactory.CreateAsync("hostedkeys", cancellationToken: cancellationToken);
    var erased = new ErasureSignal();
    var log = new WarningLog();
    IStartupStageReporter? stages = null;
    try {
      step.Name = "starting the host";
      using var host = _buildHost(service.ConnectionString, keys.ConnectionString, erased, log);
      stages = host.Services.GetService<IStartupStageReporter>();
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      step.Name = "creating the subject's keys";
      var subject = (Guid)TrackedGuid.New();
      SubjectKeyRef personal = new(subject, DataClass.PersonalData);
      SubjectKeyRef financial = new(subject, DataClass.Financial);
      var store = host.Services.GetRequiredService<ISubjectKeyStore>();
      await store.GetOrCreateManyAsync([personal, financial], cancellationToken);
      // Every outbox publish the host reports: by the time the occurrence's row is published, the receptor has run, or
      // never will.
      var published = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
      host.Services.GetHostedWorkers().OfType<OutboxDrainWorker>().Single().OnOutboxMessagePublished +=
        message => published.Writer.TryWrite(message.MessageId);

      step.Name = "scheduling the erasure";
      var pending = await host.Services.GetRequiredService<ISubjectErasureScheduler>()
        .ScheduleSubjectClassAsync(subject, DataClass.PersonalData, _serviceNow.AddDays(30), (Guid)TrackedGuid.New(), cancellationToken);
      step.Name = "waiting for the hosted pipeline to erase, or to publish the occurrence without erasing";
      var occurrencePublishedFirst = false;
      while (!erased.Task.IsCompleted && !occurrencePublishedFirst) {
        var next = published.Reader.ReadAsync(cancellationToken).AsTask();
        if (await Task.WhenAny(erased.Task, next).WaitAsync(cancellationToken) == next) {
          occurrencePublishedFirst = !erased.Task.IsCompleted
            && await _isOccurrenceOfAsync(service.ConnectionString, pending.Id, await next, cancellationToken);
        }
      }

      step.Name = "checking what was erased";
      var registry = host.Services.GetService<Whizbang.Core.Messaging.IReceptorRegistry>()?.GetType().Name ?? "none";
      await Assert.That(occurrencePublishedFirst).IsFalse()
        .Because($"(receptor registry: {registry}; logged: {string.Join(" | ", log.Entries.Where(e => e.Contains("lifecycle", StringComparison.OrdinalIgnoreCase) || e.Contains("envelope", StringComparison.OrdinalIgnoreCase) || e.Contains("Security", StringComparison.Ordinal)).Take(10))}) "
          + "the hosted pipeline hands the fired occurrence to the built-in receptor before it reports the outbox row published");
      var (selector, _) = await erased.Task;
      await Assert.That(selector.Origin).IsEqualTo(SubjectErasureOrigin.Scheduled);
      await Assert.That(selector.Level).IsEqualTo(SubjectErasureLevel.Class);
      await Assert.That(await store.DescribeAsync(SubjectKeySelector.ForSubject(subject), cancellationToken)).IsEquivalentTo([financial])
        .Because("the scheduled class is erased and the subject's other class is kept");
      var entry = (await store.ReadErasuresAsync(0, 10, cancellationToken)).Single();
      await Assert.That(entry.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Scheduled);
      await Assert.That(entry.Removed).IsEquivalentTo([personal]);
      await Assert.That(await host.Services.GetRequiredService<ISubjectErasureScheduler>().ListAsync(cancellationToken: cancellationToken))
        .IsEmpty().Because($"the one-shot {pending.Id} fired and is no longer pending");
      var progress = await host.Services.GetRequiredService<SubjectErasureFollower>().PollAsync(cancellationToken);
      await Assert.That(progress.Cursor).IsEqualTo(1L);
      await Assert.That(log.Entries.Where(e => e.Contains("the poll failed", StringComparison.Ordinal))).IsEmpty()
        .Because("the follower's first poll waits for the key database's tables, so a starting service logs no failed poll");
      await using (var connection = new NpgsqlConnection(service.ConnectionString)) {
        await connection.OpenAsync(cancellationToken);
        await using var tombstone = new NpgsqlCommand("SELECT origin FROM wh_subject_erasure_tombstones", connection);
        await Assert.That((string)(await tombstone.ExecuteScalarAsync(cancellationToken))!).IsEqualTo("scheduled");
      }

      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      var stage = stages?.Current is { } current ? $"{current.Stage}: {current.Message}" : "none";
      throw new TimeoutException(
        $"The test hung while {step.Name}. Startup stage: {stage}. {await _describeAsync(service.ConnectionString)}. "
        + $"Logged: {string.Join(" | ", log.Entries.Take(12))}");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(service.Name, cancellationToken: CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(keys.Name, cancellationToken: CancellationToken.None);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task UnderShippedMessageSecurity_TheHookIsAskedFirst_ASkippedErasureNeverRuns_AndTheOtherRunsAsItsPrincipalAsync(CancellationToken testToken) {
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; every step waits on its own signal
    var cancellationToken = hang.Token;
    var step = new Step { Name = "creating the databases" };
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var service = await PerTestDatabaseFactory.CreateAsync("hostedhook", cancellationToken: cancellationToken);
    var keys = await PerTestDatabaseFactory.CreateAsync("hostedhookkeys", cancellationToken: cancellationToken);
    var erased = new ErasureSignal();
    var log = new WarningLog();
    var hook = new RecordingHook();
    IStartupStageReporter? stages = null;
    try {
      step.Name = "starting the host";
      using var host = _buildHost(service.ConnectionString, keys.ConnectionString, erased, log, hook);
      stages = host.Services.GetService<IStartupStageReporter>();
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var skipped = (Guid)TrackedGuid.New();
      var kept = (Guid)TrackedGuid.New();
      var authority = (Guid)TrackedGuid.New();
      SubjectKeyRef skippedKey = new(skipped, DataClass.PersonalData);
      SubjectKeyRef keptKey = new(kept, DataClass.PersonalData);
      var store = host.Services.GetRequiredService<ISubjectKeyStore>();
      await store.GetOrCreateManyAsync([skippedKey, keptKey], cancellationToken);
      var scheduler = host.Services.GetRequiredService<ISubjectErasureScheduler>();

      step.Name = "scheduling the erasures";
      // The first is due before the second, so its occurrence is ahead of the second's on their stream.
      // The hook is told before the schedule exists (its id is derived from its target), so it cannot fire unseen.
      hook.Skip(SubjectErasureSchedule.IdOf(new ScheduledSubjectErasure(skipped, null, null)));
      var first = await scheduler.ScheduleSubjectAsync(skipped, _serviceNow.AddDays(30), authority, cancellationToken);
      var second = await scheduler.ScheduleSubjectAsync(kept, _serviceNow.AddDays(31), authority, cancellationToken);
      step.Name = "waiting for the second erasure to run";
      var (selector, userId) = await erased.Task.WaitAsync(cancellationToken);

      step.Name = "checking what ran";
      await Assert.That(selector.Subjects).IsEquivalentTo([kept]).Because("the skipped erasure never ran; the other did");
      await Assert.That(userId).IsEqualTo(authority.ToString())
        .Because("the receptor, and the erasure it asks for, run under the principal the schedule names");
      await Assert.That(hook.Asked.Select(c => c.ScheduleId)).IsEquivalentTo([first.Id, second.Id])
        .Because("the pre-fire hook is asked about every occurrence before it is delivered");
      await Assert.That(hook.Asked.All(c => c.AuthorityPrincipalId == authority)).IsTrue();
      await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Subjects = [skipped, kept] }, cancellationToken))
        .IsEquivalentTo([skippedKey]);
      // #3406: what the hook decided is recorded by the completion of the dropped row, which the completion flush writes
      // in a batch. The skipped occurrence was completed before the second one ran, so once the flush is idle it has landed.
      await host.Services.GetRequiredService<Whizbang.Core.Workers.OutboxCompletionFlushWorker>().WaitForIdleAsync(cancellationToken);
      await using (var connection = new NpgsqlConnection(service.ConnectionString)) {
        await connection.OpenAsync(cancellationToken);
        await using var runs = new NpgsqlCommand(
          "SELECT string_agg(status::text, ',' ORDER BY run_id) FROM wh_schedule_runs WHERE schedule_id = $1", connection);
        runs.Parameters.AddWithValue(first.Id);
        await Assert.That((string)(await runs.ExecuteScalarAsync(cancellationToken))!).IsEqualTo("2")
          .Because("the row the fire wrote says the hook skipped it: one row per occurrence (#3406)");
      }

      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      var stage = stages?.Current is { } current ? $"{current.Stage}: {current.Message}" : "none";
      throw new TimeoutException(
        $"The test hung while {step.Name}. Startup stage: {stage}. {await _describeAsync(service.ConnectionString)}. "
        + $"Hook asked: {hook.Asked.Count}. Logged: {string.Join(" | ", log.Entries.Where(e => !e.Contains("lifecycle", StringComparison.OrdinalIgnoreCase) || e.Contains("fail", StringComparison.OrdinalIgnoreCase)).Take(14))}");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(service.Name, cancellationToken: CancellationToken.None);
      await PerTestDatabaseFactory.DropAsync(keys.Name, cancellationToken: CancellationToken.None);
    }
  }

  /// <summary>The application's pre-fire hook: records each occurrence it is asked about, and skips the schedules told to.</summary>
  private sealed class RecordingHook : IScheduleFireHook {
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _skip = new();

    public System.Collections.Concurrent.ConcurrentQueue<ScheduleFireContext> Asked { get; } = new();

    public void Skip(Guid scheduleId) => _skip[scheduleId] = 0;

    public ValueTask<FireDecision> OnBeforeFireAsync(ScheduleFireContext context, CancellationToken cancellationToken = default) {
      Asked.Enqueue(context);
      return ValueTask.FromResult(_skip.ContainsKey(context.ScheduleId) ? FireDecision.Skip() : FireDecision.Proceed());
    }
  }

  // What the service database holds of the schedule, its runs and its outbox rows, for a hang's report.
  private static async Task<string> _describeAsync(string connectionString) {
    try {
      await using var connection = new NpgsqlConnection(connectionString);
      await connection.OpenAsync(CancellationToken.None);
      await using var command = new NpgsqlCommand("""
        SELECT 'schedules: ' || coalesce((SELECT string_agg(status::text || '@' || next_fire_at::text, ', ') FROM wh_schedules), 'none')
          || '; runs: ' || (SELECT count(*) FROM wh_schedule_runs)
          || '; outbox: ' || coalesce((SELECT string_agg(split_part(message_type, ',', 1) || ' dest=' || coalesce(destination, 'null') || ' status=' || status::text
               || ' attempts=' || attempts::text || ' leased=' || (instance_id IS NOT NULL)::text || ' due=' || coalesce(scheduled_for::text, 'now'), ' | ') FROM wh_outbox), 'none')
          || '; instances: ' || (SELECT count(*) FROM wh_service_instances)
        """, connection);
      return (string)(await command.ExecuteScalarAsync(CancellationToken.None))!;
    } catch (NpgsqlException ex) {
      return $"The database could not be read: {ex.Message}";
    }
  }

  // Whether the published outbox message is the occurrence the schedule fired, by the engine's run log.
  private static async Task<bool> _isOccurrenceOfAsync(string connectionString, Guid scheduleId, Guid messageId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM wh_schedule_runs WHERE schedule_id = $1 AND occurrence_id = $2)", connection);
    command.Parameters.AddWithValue(scheduleId);
    command.Parameters.AddWithValue(messageId);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private static IHost _buildHost(
      string serviceConnection, string keyConnection, ErasureSignal erased, WarningLog log, IScheduleFireHook? hook = null) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = serviceConnection });
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(log);
    builder.Logging.SetMinimumLevel(LogLevel.Debug);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // Without a publish strategy a host's outbox drain is disabled; this is what a transport package registers.
    builder.Services.AddDrainingInMemoryOutbox();
    // The scheduler on the test's clock (see the class remarks), and the service's eraser reporting each erasure it
    // makes. Both are registered first, so the turnkey registrations below keep them.
    var serviceClock = new ErasureClock(_serviceNow);
    builder.Services.AddSingleton<ISubjectErasureScheduler>(sp => new SubjectErasureScheduler(
      sp.GetRequiredService<IScheduleManager>(), sp.GetRequiredService<IPendingSubjectErasureCatalog>(), serviceClock));
    builder.Services.AddSingleton<ISubjectEraser>(sp => new SignalingEraser(new SubjectEraser(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetService<ISubjectStreamLocator>(), sp.GetService<Whizbang.Core.Signals.ISignalBus>(),
      sp.GetRequiredService<SubjectDataProtectionMetrics>()), erased, sp.GetRequiredService<IScopeContextAccessor>()));
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic(SHARED_TOPIC);
        r.Outbox.UseSharedTopic(SHARED_TOPIC);
      })
      .WithEFCore<ProtectedDrainDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    builder.Services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = keyConnection;
      options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    if (hook is null) {
      // No caller is required: allowed, as a test host with no authentication allows it.
      builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    } else {
      // Message security as shipped (no anonymous messages), and the application's pre-fire hook.
      builder.Services.AddSingleton(hook);
    }
    return builder.Build();
  }

  /// <summary>Keeps the warnings and errors the host logs, for a hang's report.</summary>
  private sealed class WarningLog : ILoggerProvider {
    public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);

    public void Dispose() {
      // Nothing to release.
    }

    private sealed class Logger(string category, System.Collections.Concurrent.ConcurrentQueue<string> entries) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) =>
        logLevel >= LogLevel.Warning || (logLevel >= LogLevel.Debug && category.EndsWith("OutboxDrainWorker", StringComparison.Ordinal));

      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        if (IsEnabled(logLevel)) {
          var text = $"{category.Split('.')[^1]}: {formatter(state, exception)} {exception?.Message}";
          entries.Enqueue(text.Length > 300 ? text[..300] : text);
        }
      }
    }
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Completes with the selector of the first erasure the service makes.</summary>
  private sealed class ErasureSignal {
    private readonly TaskCompletionSource<(SubjectKeySelector Selector, string? UserId)> _signal =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<(SubjectKeySelector Selector, string? UserId)> Task => _signal.Task;

    public void Set(SubjectKeySelector selector, string? userId) => _signal.TrySetResult((selector, userId));
  }

  /// <summary>The service's eraser, reporting each erasure once it is made.</summary>
  private sealed class SignalingEraser(ISubjectEraser inner, ErasureSignal erased, IScopeContextAccessor scopes) : ISubjectEraser {
    public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectAsync(subject, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectClassAsync(subject, dataClass, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
        Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectPurposeAsync(subject, dataClass, purpose, dryRun, cancellationToken);

    public async ValueTask<SubjectErasureResult> EraseManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
      // The security context the receptor's call runs under, read where the erasure is asked for.
      var userId = scopes.Current?.Scope.UserId;
      var result = await inner.EraseManyAsync(selector, dryRun, cancellationToken);
      erased.Set(selector, userId);
      return result;
    }
  }
}
