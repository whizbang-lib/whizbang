// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core;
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

/// <summary>The occurrence the hosted temporal engine tests schedule (#3413); its label says which schedule fired it.</summary>
public record HostedTemporalOccurrence([property: StreamId] Guid StreamId, string Label) : IEvent;

/// <summary>How a <see cref="TemporalEngineHost"/> is set up, beyond the way a consumer starts a service.</summary>
[Flags]
internal enum TemporalHostSetup {
  /// <summary>As a consumer starts it, with no pre-fire hook.</summary>
  None = 0,

  /// <summary>The application registers a pre-fire hook (<see cref="ScriptedFireHook"/>).</summary>
  Hook = 1,

  /// <summary>
  /// The outbox drain hands an occurrence's outcome (its failure, or its completion) over only once the host's own flush
  /// has written it: see <see cref="LandedFailureChannel"/>.
  /// </summary>
  OutcomesLandInTheDrain = 2,

  /// <summary>
  /// The service registers no transport package and no stand-in for one (#3408): it gets the publish strategy that
  /// reports itself unconfigured, as a single service or a worker-only process does.
  /// </summary>
  NoTransport = 4,

  /// <summary>
  /// The service refuses a message with no security context (#3412), as a service with a strict message security policy
  /// does; without this flag the host allows one, as a test host with no authentication does.
  /// </summary>
  StrictSecurity = 8,
}

/// <summary>
/// A service started the way a consumer starts it, on a database of its own, for the hosted temporal engine tests
/// (#3413): the host's own schedule worker claims a due schedule, the occurrence goes through the outbox, the outbox drain
/// asks the pre-fire hook and hands the occurrence to the receptor, and a receptor's failure goes through the failure
/// flush. Nothing here calls a claim, a drain, a flush or a receptor.
/// </summary>
/// <remarks>
/// <para>
/// Time. The engine decides what is due on the database's clock, so a test never moves a clock and never waits for one:
/// it sets a schedule's first fire, or a row's <c>scheduled_for</c>, relative to the database's now
/// (<see cref="DatabaseNowAsync"/>), days apart, so the outcome is the same however long the test takes.
/// </para>
/// <para>
/// Waiting. A test waits on the signal of the transition it asserts: the receptor being called
/// (<see cref="OccurrenceProbe{TOccurrence}.CallAsync"/>), the hook being asked (<see cref="ScriptedFireHook.AskAsync"/>). A write a
/// worker makes after such a signal (a failure recorded, a deferral stored, a completion landed) is read with
/// <see cref="WhenAsync"/>, which reads the database again each time a worker reports a pass, never on a timer: every
/// such write is followed by its worker's report, and every report is kept until it is read, so the read after the
/// write's report sees it. Something that must not have happened is proven by a later occurrence that went the same way
/// and did happen (<see cref="SentinelAsync"/>, <see cref="ClaimPassSentinelAsync"/>).
/// </para>
/// </remarks>
internal sealed class TemporalEngineHost {
  public const short ACTIVE = 0;
  public const short PAUSED = 1;
  public const short COMPLETED = 2;
  public const short CANCELED = 3;

  // wh_schedule_runs.status (#3406): one row per occurrence, written as fired and then given what became of it.
  public const short RUN_FAILED = 1;
  public const short RUN_SKIPPED = 2;
  public const short RUN_SUCCEEDED = 4;
  public const short RUN_CANCELED = 6;

  /// <summary>A first fire long before the database's now: due the moment it is stored.</summary>
  public static readonly DateTimeOffset AlreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private readonly Channel<byte> _reports = Channel.CreateUnbounded<byte>();
  private readonly string _connectionString;
  private readonly IHost _host;
  private readonly HostLog _log;
  private string _step = "starting";

  private TemporalEngineHost(
      string connectionString, IHost host, HostLog log, OccurrenceProbe<HostedTemporalOccurrence> probe, ScriptedFireHook? hook) {
    _connectionString = connectionString;
    _host = host;
    _log = log;
    Probe = probe;
    Hook = hook;
  }

  /// <summary>The receptor every occurrence of <see cref="HostedTemporalOccurrence"/> reaches.</summary>
  public OccurrenceProbe<HostedTemporalOccurrence> Probe { get; }

  /// <summary>The service's pre-fire hook, when the test registered one.</summary>
  public ScriptedFireHook? Hook { get; }

  public IScheduleManager Schedules => _host.Services.GetRequiredService<IScheduleManager>();

  /// <summary>The service's own dispatcher, for a message the application sends.</summary>
  public IDispatcher Dispatcher => _host.Services.GetRequiredService<IDispatcher>();

  /// <summary>The service's own services, for one the application resolves (#3412: the saga deadline scheduler).</summary>
  public IServiceProvider Services => _host.Services;

  /// <summary>
  /// Registers a receptor of <see cref="HostedTemporalOccurrence"/> at <paramref name="stage"/> and returns it (#3412):
  /// where an occurrence that is sent is received, as <see cref="Probe"/> is where one the drain delivers is.
  /// </summary>
  public OccurrenceProbe<HostedTemporalOccurrence> ListenAt(LifecycleStage stage) {
    var probe = new OccurrenceProbe<HostedTemporalOccurrence> { Reported = _report };
    _host.Services.GetRequiredService<IReceptorRegistry>().Register<HostedTemporalOccurrence>(probe, stage);
    return probe;
  }

  /// <summary>The service's publish strategy: the one a transport package registered, or the unconfigured one.</summary>
  public IMessagePublishStrategy PublishStrategy => _host.Services.GetRequiredService<IMessagePublishStrategy>();

  /// <summary>
  /// How many times the outbox drain has said it left a row because it needs a transport and none is registered (#3408).
  /// </summary>
  public int LeftForATransport => _log.LeftForATransport;

  /// <summary>Names what the test is doing, for a hang's report.</summary>
  public void Step(string name) => _step = name;

  /// <summary>
  /// Runs <paramref name="test"/> against a started host on a database of its own, and stops and drops both after it.
  /// A hang detector covers the whole test inside its timeout: every step waits on its own signal, and nothing passes or
  /// fails on elapsed time unless the test hangs, when the failure names the step and what the database holds.
  /// </summary>
  public static Task RunAsync(
      string databasePrefix, TemporalHostSetup setup, Func<TemporalEngineHost, CancellationToken, Task> test, CancellationToken testToken) =>
    RunAsync(databasePrefix, setup, settings: null, test, testToken);

  /// <summary>
  /// <see cref="RunAsync(string, TemporalHostSetup, Func{TemporalEngineHost, CancellationToken, Task}, CancellationToken)"/>,
  /// with <paramref name="settings"/> added to the service's configuration as an application's own settings are.
  /// </summary>
  public static async Task RunAsync(
      string databasePrefix, TemporalHostSetup setup, IReadOnlyDictionary<string, string?>? settings,
      Func<TemporalEngineHost, CancellationToken, Task> test, CancellationToken testToken) {
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(240)); // review-checks:allow: a hang detector only; see the summary above
    var cancellationToken = hang.Token;
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    // A copy of the migrated schema template (#2167): the host finds its schema current, as a service does on any
    // start but its first.
    var database = await EFCoreSchemaTemplate.CreateDatabaseAsync(databasePrefix, cancellationToken);
    TemporalEngineHost? engine = null;
    using var log = new HostLog();
    try {
      var probe = new OccurrenceProbe<HostedTemporalOccurrence>();
      var hook = setup.HasFlag(TemporalHostSetup.Hook) ? new ScriptedFireHook() : null;
      using var host = _buildHost(database.ConnectionString, hook, log, setup, settings);
      engine = new TemporalEngineHost(database.ConnectionString, host, log, probe, hook);
      probe.Reported = engine._report;
      log.Reported = engine._report;
      if (hook is not null) {
        hook.Reported = engine._report;
      }
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      // Where a service receives its own schedules' occurrences: the stage the built-in schedule receptors register at.
      host.Services.GetRequiredService<IReceptorRegistry>().Register<HostedTemporalOccurrence>(probe, LifecycleStage.PreOutboxInline);
      engine._listenToTheWorkers();
      await test(engine, cancellationToken);
      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException(
        $"The test hung while {engine?._step ?? "starting the host"}. {await _describeAsync(database.ConnectionString)}. "
        + $"Logged: {string.Join(" | ", log.Entries.TakeLast(12))}");
    } finally {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(database.ConnectionString));
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  private static IHost _buildHost(
      string connectionString, IScheduleFireHook? hook, HostLog log, TemporalHostSetup setup, IReadOnlyDictionary<string, string?>? settings) {
    var withTransport = !setup.HasFlag(TemporalHostSetup.NoTransport);
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = connectionString });
    if (settings is not null) {
      builder.Configuration.AddInMemoryCollection(settings);
    }
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(log);
    builder.Logging.SetMinimumLevel(LogLevel.Debug);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    if (withTransport) {
      // What a transport package registers. Without it the host's outbox drain sends nothing (#3408).
      builder.Services.AddDrainingInMemoryOutbox();
    }
    if (setup.HasFlag(TemporalHostSetup.OutcomesLandInTheDrain)) {
      // Registered first, so the framework's own registrations of the two channels keep these.
      builder.Services.AddSingleton<IFailureChannel>(sp => new LandedFailureChannel(sp.GetRequiredService<FailureFlushWorker>));
      builder.Services.AddSingleton<IOutboxCompletionChannel>(
        sp => new LandedCompletionChannel(sp.GetRequiredService<OutboxCompletionFlushWorker>));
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
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it, unless the test
    // is about a service that refuses them.
    builder.Services.Replace(ServiceDescriptor.Singleton(
      new MessageSecurityOptions { AllowAnonymous = !setup.HasFlag(TemporalHostSetup.StrictSecurity) }));
    if (hook is not null) {
      // The application's pre-fire hook, registered as an application registers it.
      builder.Services.AddSingleton(hook);
    }
    return builder.Build();
  }

  // Every pass a worker of the delivery path reports is kept for WhenAsync to read the database after.
  private void _listenToTheWorkers() {
    var drain = _host.Services.GetHostedWorkers().OfType<OutboxDrainWorker>().Single();
    drain.OnWorkProcessingIdle += _report;
    drain.OnOutboxMessagePublished += _ => _report();
    _host.Services.GetHostedWorkers().OfType<FailureFlushWorker>().Single().OnWorkProcessingIdle += _report;
    _host.Services.GetHostedWorkers().OfType<OutboxCompletionFlushWorker>().Single().OnWorkProcessingIdle += _report;
    // A claim that returned work: what a test of a row the drain leaves alone reads the row's lease after.
    _host.Services.GetHostedWorkers().OfType<ClaimWorker>().Single().OnBatchClaimed += _ => _report();
  }

  private void _report() => _reports.Writer.TryWrite(0);

  /// <summary>
  /// Completes once <paramref name="reached"/> reads true. It is read now and again after each report of a worker's pass,
  /// the receptor being called or the hook being asked; never on a timer. See the class remarks for why no write is
  /// missed.
  /// </summary>
  public async Task WhenAsync(string step, Func<Task<bool>> reached, CancellationToken cancellationToken) {
    Step(step);
    while (!await reached()) {
      _ = await _reports.Reader.ReadAsync(cancellationToken);
    }
  }

  /// <summary>The database's now: what the engine judges due by.</summary>
  public async Task<DateTimeOffset> DatabaseNowAsync(CancellationToken cancellationToken) =>
    _utc(await ScalarAsync<DateTime>("SELECT date_trunc('second', NOW())", cancellationToken));

  /// <summary>
  /// A schedule of <see cref="HostedTemporalOccurrence"/> on a stream of its own, with its id set so a test can tell the
  /// hook about it before it exists. The label is the schedule's key and what its occurrences carry.
  /// </summary>
  public static ScheduleDefinition Definition(string label, RecurrenceKind kind = RecurrenceKind.OneShot) {
    var stream = (Guid)TrackedGuid.New();
    return new ScheduleDefinition {
      ScheduleId = (Guid)TrackedGuid.New(),
      Key = label,
      StreamId = stream,
      Kind = kind,
      Interval = kind == RecurrenceKind.Interval ? TimeSpan.FromDays(1) : null,
      EventType = TypeNameFormatter.Format(typeof(HostedTemporalOccurrence)),
      EventDataJson = EventData(stream, label),
      AuthorityPrincipalId = (Guid)TrackedGuid.New(),
    };
  }

  /// <summary>An occurrence's payload, as the service's own serializer writes it.</summary>
  public static string EventData(Guid stream, string label) => JsonSerializer.Serialize(
    new HostedTemporalOccurrence(stream, label), JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(HostedTemporalOccurrence)));

  /// <summary>
  /// Proves the schedule worker claimed and the outbox drain delivered after this call began: a one-shot, due the moment
  /// it is stored, is created and its occurrence is awaited at the receptor. A claim takes every due schedule this
  /// instance may fire in one statement, so a schedule stored before this call was read by the claim that fired the
  /// sentinel, or by one before it.
  /// </summary>
  public async Task SentinelAsync(CancellationToken cancellationToken) {
    var sentinel = Definition("sentinel-" + TrackedGuid.New().Value.ToString("N")) with { StartAt = AlreadyDue };
    Step($"waiting for the sentinel {sentinel.Key} to be delivered");
    _ = await Schedules.CreateAsync(sentinel, cancellationToken);
    _ = await Probe.CallAsync(sentinel.Key!, 1).WaitAsync(cancellationToken);
  }

  /// <summary>
  /// Proves the outbox claim made a pass after this call began, and took a row that was due: the sentinel's occurrence
  /// is deferred by the hook to a time already past, which releases it, so only a claim pass brings it back to be
  /// delivered. A row that pass left alone was not due to it. Needs the host's hook.
  /// </summary>
  public async Task ClaimPassSentinelAsync(CancellationToken cancellationToken) {
    var hook = Hook ?? throw new InvalidOperationException("The claim pass sentinel needs the host's pre-fire hook.");
    var sentinel = Definition("claim-sentinel-" + TrackedGuid.New().Value.ToString("N")) with { StartAt = AlreadyDue };
    hook.Script(sentinel.ScheduleId!.Value, (ask, _) => ask == 1 ? FireDecision.Defer(AlreadyDue) : FireDecision.Proceed());
    Step($"waiting for the claim pass sentinel {sentinel.Key} to be claimed again and delivered");
    _ = await Schedules.CreateAsync(sentinel, cancellationToken);
    _ = await Probe.CallAsync(sentinel.Key!, 1).WaitAsync(cancellationToken);
  }

  public async Task<StoredSchedule> ScheduleAsync(Guid scheduleId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("""
      SELECT status, next_fire_at, last_fire_at, occurrence_count, authority_claims::text, event_data::text, scope::text, version
      FROM wh_schedules WHERE schedule_id = $1
      """, connection);
    command.Parameters.Add(new NpgsqlParameter { Value = scheduleId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) {
      throw new InvalidOperationException($"No schedule {scheduleId} is stored.");
    }
    return new StoredSchedule(
      reader.GetInt16(0),
      _utc(reader.GetDateTime(1)),
      reader.IsDBNull(2) ? null : _utc(reader.GetDateTime(2)),
      reader.GetInt64(3),
      reader.IsDBNull(4) ? null : reader.GetString(4),
      reader.IsDBNull(5) ? null : reader.GetString(5),
      reader.IsDBNull(6) ? null : reader.GetString(6),
      reader.GetInt64(7));
  }

  /// <summary>The schedule's run history, oldest first.</summary>
  public async Task<IReadOnlyList<StoredRun>> RunsAsync(Guid scheduleId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(
      "SELECT occurrence_id, status, error_message FROM wh_schedule_runs WHERE schedule_id = $1 ORDER BY run_id", connection);
    command.Parameters.Add(new NpgsqlParameter { Value = scheduleId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var runs = new List<StoredRun>();
    while (await reader.ReadAsync(cancellationToken)) {
      runs.Add(new StoredRun(reader.GetGuid(0), reader.GetInt16(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
    }
    return runs;
  }

  /// <summary>
  /// What the outbox holds of the occurrences fired for the schedule, oldest first: an occurrence is gone from it once
  /// its completion has landed.
  /// </summary>
  public async Task<IReadOnlyList<StoredOccurrence>> PendingOccurrencesAsync(Guid scheduleId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("""
      SELECT message_id, (status & 32768) <> 0, scheduled_for::text, instance_id IS NOT NULL, attempts, error
      FROM wh_outbox
      WHERE metadata->>'scheduleId' = $1 AND processed_at IS NULL AND published_at IS NULL
      ORDER BY created_at, message_id
      """, connection);
    command.Parameters.Add(new NpgsqlParameter { Value = scheduleId.ToString() });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var rows = new List<StoredOccurrence>();
    while (await reader.ReadAsync(cancellationToken)) {
      rows.Add(new StoredOccurrence(
        reader.GetGuid(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3),
        Convert.ToInt32(reader.GetValue(4), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(5) ? null : reader.GetString(5)));
    }
    return rows;
  }

  public async Task<T> ScalarAsync<T>(string sql, CancellationToken cancellationToken, params object[] arguments) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var argument in arguments) {
      command.Parameters.Add(new NpgsqlParameter { Value = argument });
    }
    return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <summary>Runs a statement; the number of rows it changed.</summary>
  public async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params object[] arguments) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var argument in arguments) {
      command.Parameters.Add(new NpgsqlParameter { Value = argument });
    }
    return await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static DateTimeOffset _utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

  // What the database holds of the schedules, their runs and the outbox, for a hang's report.
  private static async Task<string> _describeAsync(string connectionString) {
    try {
      await using var connection = new NpgsqlConnection(connectionString);
      await connection.OpenAsync(CancellationToken.None);
      await using var command = new NpgsqlCommand("""
        SELECT 'schedules: ' || coalesce((SELECT string_agg(coalesce(schedule_key, '?') || ' status=' || status::text || ' count=' || occurrence_count::text
                 || ' next=' || next_fire_at::text, ', ') FROM wh_schedules), 'none')
          || '; runs: ' || coalesce((SELECT string_agg(status::text, ',' ORDER BY run_id) FROM wh_schedule_runs), 'none')
          || '; outbox: ' || coalesce((SELECT string_agg('status=' || status::text || ' attempts=' || attempts::text
                 || ' leased=' || (instance_id IS NOT NULL)::text || ' due=' || coalesce(scheduled_for::text, 'now'), ' | ') FROM wh_outbox), 'none')
          || '; now: ' || NOW()::text
        """, connection);
      return (string)(await command.ExecuteScalarAsync(CancellationToken.None))!;
    } catch (NpgsqlException ex) {
      return $"The database could not be read: {ex.Message}";
    }
  }

  /// <summary>A row of <c>wh_schedules</c>.</summary>
  public sealed record StoredSchedule(
    short Status, DateTimeOffset NextFireAt, DateTimeOffset? LastFireAt, long Occurrences, string? AuthorityClaims,
    string? Payload, string? Scope, long Version);

  /// <summary>A row of <c>wh_schedule_runs</c>.</summary>
  public sealed record StoredRun(Guid OccurrenceId, short Status, string? Note);

  /// <summary>An occurrence's row of <c>wh_outbox</c>, while it is not completed.</summary>
  public sealed record StoredOccurrence(Guid MessageId, bool Failed, string? ScheduledFor, bool Leased, int Attempts, string? Error);
}

/// <summary>
/// The host's failure channel, for a test of what a failed delivery leaves behind: it hands the failure to the host's own
/// failure flush, as the default channel does, and returns once that flush has written it.
/// </summary>
/// <remarks>
/// With the default channel the drain goes on as soon as a failure is queued, and the claim offers a stream again
/// whenever it holds a leased row and is not being drained. A stream drained again before the queued failure (or
/// completion) is written has its row fetched a second time, as if nothing had happened to it. Whether that happens
/// depends on which of the two runs first, so a host whose test asserts what an outcome leaves behind, or how often
/// the pre-fire hook was asked, takes that order out: the outcome is written while the stream is still being drained.
/// The channels are the seam the framework names for a host to supply its own.
/// </remarks>
internal sealed class LandedFailureChannel(Func<FailureFlushWorker> flush) : IFailureChannel {
  /// <inheritdoc />
  public async ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
    var worker = flush();
    await worker.EnqueueAsync(category, failure, cancellationToken);
    await worker.WaitForIdleAsync(cancellationToken);
  }
}

/// <summary>
/// The host's outbox completion channel that returns once the host's own completion flush has written the completion;
/// see <see cref="LandedFailureChannel"/> for why.
/// </summary>
internal sealed class LandedCompletionChannel(Func<OutboxCompletionFlushWorker> flush) : IOutboxCompletionChannel {
  /// <inheritdoc />
  public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) =>
    EnqueueAsync(outboxMessageId, sentWithoutPosition: false, cancellationToken);

  /// <inheritdoc />
  public async ValueTask EnqueueAsync(Guid outboxMessageId, bool sentWithoutPosition, CancellationToken cancellationToken = default) {
    var worker = flush();
    await worker.EnqueueAsync(outboxMessageId, sentWithoutPosition, cancellationToken);
    await worker.WaitForIdleAsync(cancellationToken);
  }
}

/// <summary>
/// Keeps what the host logs at warning and above, and each stage the receptor invoker says it skipped, for a hang's
/// report; and counts each time the outbox drain says it left a row for a transport the host does not have (#3408),
/// which is the drain's own word that a pass saw the row.
/// </summary>
internal sealed class HostLog : ILoggerProvider {
  private const string RECEPTOR_INVOKER = "Whizbang.Core.Messaging.ReceptorInvoker";
  private const string OUTBOX_DRAIN = "Whizbang.Core.Workers.OutboxDrainWorker";

  // OutboxDrainWorker.LogLeftForATransport.
  private const int LEFT_FOR_A_TRANSPORT = 63;
  private int _leftForATransport;

  public ConcurrentQueue<string> Entries { get; } = new();

  /// <summary>How many times the outbox drain has said it left a row for a transport.</summary>
  public int LeftForATransport => Volatile.Read(ref _leftForATransport);

  /// <summary>Told each time the drain says so, after it is counted.</summary>
  public Action? Reported { get; set; }

  public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);

  public void Dispose() {
    // Nothing to release.
  }

  private sealed class Logger(string category, HostLog owner) : ILogger {
    private readonly ConcurrentQueue<string> entries = owner.Entries;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) =>
      logLevel >= LogLevel.Warning || (logLevel >= LogLevel.Debug && category is RECEPTOR_INVOKER or OUTBOX_DRAIN);

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (!IsEnabled(logLevel)) {
        return;
      }
      if (category == OUTBOX_DRAIN && eventId.Id == LEFT_FOR_A_TRANSPORT) {
        _ = Interlocked.Increment(ref owner._leftForATransport);
        owner.Reported?.Invoke();
        return;
      }
      var text = formatter(state, exception);
      if (logLevel >= LogLevel.Warning || text.Contains("Skipped", StringComparison.Ordinal)) {
        var entry = $"{category.Split('.')[^1]}: {text} {exception?.Message}";
        entries.Enqueue(entry.Length > 300 ? entry[..300] : entry);
      }
    }
  }
}

/// <summary>
/// The receptor of <see cref="HostedTemporalOccurrence"/>: records each call with the message, the principal and the
/// tenant it ran under, and fails the calls a test tells it to.
/// </summary>
/// <remarks>
/// Generic so the receptor generator leaves it alone: the host registers the one instance the test reads, at the stage a
/// service receives its own occurrences at, and no other is built or invoked.
/// </remarks>
internal sealed class OccurrenceProbe<TOccurrence> : IReceptor<TOccurrence> where TOccurrence : HostedTemporalOccurrence {
  private readonly Lock _gate = new();
  private readonly List<OccurrenceCall> _calls = [];
  private readonly Dictionary<(string Label, int Number), TaskCompletionSource<OccurrenceCall>> _signals = [];
  private readonly ConcurrentDictionary<string, Func<int, Exception?>> _failures = new();

  /// <summary>Told of each call, after it is recorded.</summary>
  public Action? Reported { get; set; }

  /// <summary>Completes when the receptor is called for the <paramref name="number"/>th time with <paramref name="label"/>.</summary>
  public Task<OccurrenceCall> CallAsync(string label, int number) {
    lock (_gate) {
      return _signal(label, number).Task;
    }
  }

  /// <summary>The calls made with <paramref name="label"/> so far, in order.</summary>
  public IReadOnlyList<OccurrenceCall> CallsOf(string label) {
    lock (_gate) {
      return [.. _calls.Where(c => c.Label == label)];
    }
  }

  /// <summary>Makes the calls with <paramref name="label"/> fail when <paramref name="failure"/> returns an exception for the call's number.</summary>
  public void FailWhen(string label, Func<int, Exception?> failure) => _failures[label] = failure;

  /// <inheritdoc />
  public ValueTask HandleAsync(TOccurrence message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    OccurrenceCall call;
    TaskCompletionSource<OccurrenceCall> signal;
    lock (_gate) {
      var scope = ScopeContextAccessor.CurrentContext?.Scope;
      call = new OccurrenceCall(
        _calls.Count(c => c.Label == message.Label) + 1, message.Label, message.StreamId,
        MessageContextAccessor.CurrentContext?.MessageId.Value, scope?.UserId, scope?.TenantId);
      _calls.Add(call);
      signal = _signal(call.Label, call.Number);
    }
    signal.TrySetResult(call);
    Reported?.Invoke();
    return _failures.TryGetValue(call.Label, out var failure) && failure(call.Number) is { } exception
      ? ValueTask.FromException(exception)
      : ValueTask.CompletedTask;
  }

  private TaskCompletionSource<OccurrenceCall> _signal(string label, int number) {
    if (!_signals.TryGetValue((label, number), out var signal)) {
      _signals[(label, number)] = signal = new TaskCompletionSource<OccurrenceCall>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    return signal;
  }
}

/// <summary>One call of <see cref="OccurrenceProbe{TOccurrence}"/>.</summary>
internal sealed record OccurrenceCall(int Number, string Label, Guid StreamId, Guid? MessageId, string? UserId, string? TenantId);

/// <summary>
/// The application's pre-fire hook: records each occurrence it is asked about and answers as the test scripted for the
/// occurrence's schedule, proceeding when it scripted nothing.
/// </summary>
internal sealed class ScriptedFireHook : IScheduleFireHook {
  private readonly Lock _gate = new();
  private readonly List<ScheduleFireContext> _asks = [];
  private readonly Dictionary<(Guid Schedule, int Number), TaskCompletionSource<ScheduleFireContext>> _signals = [];
  private readonly ConcurrentDictionary<Guid, Func<int, ScheduleFireContext, FireDecision>> _scripts = new();

  /// <summary>Told of each ask, after it is recorded.</summary>
  public Action? Reported { get; set; }

  /// <summary>Scripts the answers for a schedule: given which ask of that schedule this is (from 1) and the occurrence.</summary>
  public void Script(Guid scheduleId, Func<int, ScheduleFireContext, FireDecision> answer) => _scripts[scheduleId] = answer;

  /// <summary>Completes when the hook is asked about the schedule for the <paramref name="number"/>th time.</summary>
  public Task<ScheduleFireContext> AskAsync(Guid scheduleId, int number) {
    lock (_gate) {
      return _signal(scheduleId, number).Task;
    }
  }

  /// <summary>What the hook was asked about the schedule so far, in order.</summary>
  public IReadOnlyList<ScheduleFireContext> AsksOf(Guid scheduleId) {
    lock (_gate) {
      return [.. _asks.Where(a => a.ScheduleId == scheduleId)];
    }
  }

  /// <inheritdoc />
  public ValueTask<FireDecision> OnBeforeFireAsync(ScheduleFireContext context, CancellationToken cancellationToken = default) {
    int number;
    TaskCompletionSource<ScheduleFireContext> signal;
    lock (_gate) {
      _asks.Add(context);
      number = _asks.Count(a => a.ScheduleId == context.ScheduleId);
      signal = _signal(context.ScheduleId, number);
    }
    var decision = _scripts.TryGetValue(context.ScheduleId, out var answer) ? answer(number, context) : FireDecision.Proceed();
    signal.TrySetResult(context);
    Reported?.Invoke();
    return ValueTask.FromResult(decision);
  }

  private TaskCompletionSource<ScheduleFireContext> _signal(Guid scheduleId, int number) {
    if (!_signals.TryGetValue((scheduleId, number), out var signal)) {
      _signals[(scheduleId, number)] = signal = new TaskCompletionSource<ScheduleFireContext>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    return signal;
  }
}
