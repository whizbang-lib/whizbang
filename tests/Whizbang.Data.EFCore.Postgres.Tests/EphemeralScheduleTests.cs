// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: a schedule honors its event type's ephemeral mode. The marking is decided when the schedule is registered and
/// travels on its row, so the database stores each occurrence as the dispatcher would have, its body removed once handled.
/// A stream holds one kind of event (WHIZ133), so a schedule on a stream that already holds permanent events goes on
/// firing permanent ones: an ephemeral one there would be refused, and the schedule would do nothing.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1613_AScheduledEventHonorsItsEphemeralMode.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleManager.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class EphemeralScheduleTests : ScheduleEngineTestBase {
  private const string ONCE_CONSUMED = "ScheduleEngine.Tick";
  private const string WITH_TTL = "ScheduleEngine.Presence";
  private const string PERMANENT = "ScheduleEngine.Fact";
  private const string SWEEP_KEY = "wh-integrity-sweep";
  private const int EPHEMERAL = (int)EventFlags.Ephemeral;
  private const int AT_MOST_ONCE = (int)EventFlags.AtMostOnce;

  /// <summary>The control stream the framework's integrity checks used before #3282; it holds permanent ticks.</summary>
  private static readonly Guid _earlierSweepStream = Guid.Parse("0f80d000-5eeb-4a9e-8c01-000000000001");

  private readonly string _key = "ephemeral-" + NewId().ToString("N");
  private readonly Guid _instance = NewId();
  private readonly WarningLog _log = new();

  [Test]
  public async Task AnOccurrenceOfAnEphemeralType_IsStoredEphemeral_AndItsBodyIsRemovedOnceHandledAsync() {
    await _manager().CreateAsync(_schedule(ONCE_CONSUMED));
    var tick = await _fireAsync();

    await Assert.That(await _flagsAsync(tick)).IsEqualTo((EPHEMERAL, EPHEMERAL)).Because("the outbox row and the stored event both carry the mark");
    await _handleAsync(tick);
    await _maintainWithNoGraceAsync();
    await Assert.That(await _bodiesAsync(tick)).IsEqualTo(0L);
  }

  [Test]
  public async Task AnOccurrenceOfAPermanentType_IsStoredPermanent_AndKeepsItsBodyAsync() {
    await _manager().CreateAsync(_schedule(PERMANENT));
    var tick = await _fireAsync();

    await Assert.That(await _flagsAsync(tick)).IsEqualTo((0, 0));
    await _handleAsync(tick);
    await _maintainWithNoGraceAsync();
    await Assert.That(await _bodiesAsync(tick)).IsEqualTo(1L);
  }

  [Test]
  public async Task ATypeWithATimeToLive_KeepsItsBodyForThatLongAsync() {
    await _manager().CreateAsync(_schedule(WITH_TTL));
    var tick = await _fireAsync();

    await Assert.That(await ScalarAsync<int>("""
      SELECT ROUND(EXTRACT(EPOCH FROM (b.metadata ->> 'ephemeral_expires_at')::timestamptz - e.created_at))::int
      FROM wh_event_store e JOIN wh_event_body b USING (event_id) WHERE e.event_id = @tick
      """, (nameof(tick), tick))).IsEqualTo(3600).Because("the type's time to live is the occurrence's, counted from when it was stored");
    await _handleAsync(tick);
    await _maintainWithNoGraceAsync();
    await Assert.That(await _bodiesAsync(tick)).IsEqualTo(1L).Because("an hour has not passed");
  }

  [Test]
  public async Task AManualTrigger_StoresAnEphemeralOccurrenceTooAsync() {
    var handle = await _manager().CreateAsync(_schedule(ONCE_CONSUMED));

    var tick = await _manager().TriggerNowAsync(handle.ScheduleId);

    await Assert.That(await _flagsAsync(tick!.Value)).IsEqualTo((EPHEMERAL, EPHEMERAL));
  }

  [Test]
  public async Task AnAtMostOnceOccurrence_CarriesBothMarksAsync() {
    await _manager().CreateAsync(_schedule(ONCE_CONSUMED) with { DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce });

    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((EPHEMERAL | AT_MOST_ONCE, EPHEMERAL | AT_MOST_ONCE));
  }

  [Test]
  public async Task ADefinitionThatSaysSo_MakesACommandsOccurrencesEphemeralAsync() {
    await _manager().CreateAsync(_schedule(PERMANENT) with { Ephemeral = true });

    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((EPHEMERAL, EPHEMERAL));
  }

  [Test]
  public async Task AScheduleTheEarlierReleaseStored_FiresPermanentEvents_UntilItIsRegisteredOnAnotherStreamAsync() {
    var definition = _schedule(ONCE_CONSUMED);
    await RegisterAsTheEarlierReleaseAsync(definition);
    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((0, 0)).Because("the mark comes with a registration, never on its own");

    await _manager().CreateAsync(definition with { StreamId = NewId() });

    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((EPHEMERAL, EPHEMERAL));
    await Assert.That(_log.Warnings).IsEmpty();
  }

  [Test]
  public async Task AScheduleOnAStreamThatHoldsPermanentTicks_KeepsFiringPermanentOnes_AndSaysSoAsync() {
    // The service was upgraded: the type is ephemeral, the stream already holds this schedule's permanent ticks.
    var definition = _schedule(ONCE_CONSUMED);
    await RegisterAsTheEarlierReleaseAsync(definition);
    await _fireAsync();

    await _manager().CreateAsync(definition);
    var tick = await _fireAsync();

    await Assert.That(await _flagsAsync(tick)).IsEqualTo((0, 0)).Because("an ephemeral tick would be refused there, and the schedule would do nothing");
    await Assert.That(await _deadLettersAsync()).IsEqualTo(0L);
    await Assert.That(_log.Warnings).Count().IsEqualTo(1);
    await Assert.That(_log.Warnings[0]).Contains(_key).And.Contains("WHIZ133");
  }

  [Test]
  public async Task AScheduleWithNoKey_KeptPermanent_IsNamedByItsIdAsync() {
    var stream = NewId();
    await RegisterAsTheEarlierReleaseAsync(_schedule(PERMANENT) with { StreamId = stream });
    await _fireAsync();

    var handle = await _manager().CreateAsync(_schedule(ONCE_CONSUMED) with { Key = null, StreamId = stream });

    await Assert.That(_log.Warnings.Single()).Contains(handle.ScheduleId.ToString());
  }

  [Test]
  public async Task DuringARollingDeploy_TheEarlierReleasesRegistration_LeavesTheMark_AndTakesItOffWhenItMovesTheStreamAsync() {
    var definition = _schedule(ONCE_CONSUMED);
    await _manager().CreateAsync(definition);
    await RegisterAsTheEarlierReleaseAsync(definition);
    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((EPHEMERAL, EPHEMERAL)).Because("the stream now holds ephemeral ticks");

    // The framework's checks: that release registers them on the stream it knows, which holds permanent ticks.
    await RegisterAsTheEarlierReleaseAsync(definition with { StreamId = NewId() });
    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((0, 0)).Because("the mark belongs to the stream it was given with");
    await Assert.That(await _deadLettersAsync()).IsEqualTo(0L);
  }

  [Test]
  public async Task TheSchedulesRow_IsLockedBeforeItsStream_AsTheClaimLocksThemAsync() {
    // The claim holds the schedule's row when it appends the occurrence, which locks the stream. A registration that asks
    // what the stream holds takes the same lock, so it must hold the row first, or the two can deadlock.
    var definition = _schedule(ONCE_CONSUMED);
    await _manager().CreateAsync(definition);
    await using var appender = await OpenAsync();
    await using var append = await appender.BeginTransactionAsync();
    await using (var locks = appender.CreateCommand()) {
      locks.CommandText = "SELECT pg_advisory_xact_lock(hashtext('wh_event_store:' || @stream::text))";
      locks.Parameters.AddWithValue("stream", definition.StreamId.ToString());
      await locks.ExecuteNonQueryAsync();
    }

    var registering = _manager().CreateAsync(definition with { EventDataJson = """{"v": 2}""" });
    while (!registering.IsCompleted && !await ScalarAsync<bool>("""
        SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                       WHERE d.datname = current_database() AND l.locktype = 'advisory' AND NOT l.granted)
        """)) {
      await Task.Yield();
    }

    await Assert.That(async () => await ExecuteAsync(
        "SELECT 1 FROM wh_schedules WHERE schedule_key = @key FOR UPDATE NOWAIT", ("key", _key)))
      .Throws<Npgsql.PostgresException>().Because("the registration waits for the stream with the row in hand");
    await append.RollbackAsync();
    await registering;
    await Assert.That((await ReadAsync(_key)).EventData).IsEqualTo("""{"v": 2}""");
  }

  [Test]
  public async Task TheIntegrityChecks_FireEphemeralTicks_OnANewControlStream_ThroughARollingDeployAsync() {
    await _registerTheSweepAsTheEarlierReleaseAsync();
    var before = await _fireAsync(SWEEP_KEY);
    await Assert.That(await _flagsAsync(before)).IsEqualTo((0, 0));

    await _startSweepAsync();
    var after = await _fireAsync(SWEEP_KEY);
    await Assert.That(await _flagsAsync(after)).IsEqualTo((EPHEMERAL, EPHEMERAL));
    await Assert.That((await ReadAsync(SWEEP_KEY)).Stream).IsNotEqualTo(_earlierSweepStream)
      .Because("the earlier stream holds permanent ticks, so an ephemeral one there would be refused");

    // An instance of the earlier release starts again, then the last instance of the new one.
    await _registerTheSweepAsTheEarlierReleaseAsync();
    await Assert.That(await _flagsAsync(await _fireAsync(SWEEP_KEY))).IsEqualTo((0, 0));
    await _startSweepAsync();
    await Assert.That(await _flagsAsync(await _fireAsync(SWEEP_KEY))).IsEqualTo((EPHEMERAL, EPHEMERAL));
    await Assert.That(await _deadLettersAsync()).IsEqualTo(0L).Because("no tick was refused at any point of the deploy");
  }

  [Test]
  public async Task AScheduledTruncate_OnTheApplicationsOwnStream_StaysPermanent_AndKeepsFiringAsync() {
    // The application chose the stream, which may hold its own permanent events now or later.
    var truncate = PrefixTruncateSchedule.Recurring(
      _key, NewId(), new ScheduledPrefixTruncate(NewId(), ThroughVersion: 7, Archive: false), TimeSpan.FromHours(1), NewId());
    await RegisterAsTheEarlierReleaseAsync(truncate);
    await _fireAsync();

    await _manager().CreateAsync(truncate);

    await Assert.That(await _flagsAsync(await _fireAsync())).IsEqualTo((0, 0));
    await Assert.That(await _deadLettersAsync()).IsEqualTo(0L);
    await Assert.That(_log.Warnings).IsEmpty();
  }

  [Test]
  public async Task AScheduledErasure_AndASagaDeadline_StayPermanentAsync() {
    // An erasure is one act on one subject, and an ephemeral event is not audited; a deadline fires on its saga's stream.
    var erasure = SubjectErasureSchedule.DefinitionOf(new ScheduledSubjectErasure(NewId(), null, null), DateTimeOffset.UnixEpoch, NewId());
    await _manager().CreateAsync(erasure);
    await Assert.That(await _flagsAsync(await _fireAsync(erasure.Key))).IsEqualTo((0, 0));

    var saga = NewId();
    await new SagaDeadlineScheduler(_manager()).SetDeadlineAsync(saga, "pay", DateTimeOffset.UnixEpoch, PERMANENT, NewId());
    await Assert.That(await _flagsAsync(await _fireAsync($"saga:{saga:N}:pay"))).IsEqualTo((0, 0));
  }

  // ── helpers ──────────────────────────────────────────────────────────────────────────────

  private ScheduleDefinition _schedule(string eventType) => Hourly(_key) with { EventType = eventType };

  /// <summary>The manager as a host builds it: its ephemeral mode resolver comes from the container.</summary>
  private PgScheduleManager _manager() => ActivatorUtilities.CreateInstance<PgScheduleManager>(new ServiceCollection()
    .AddSingleton(Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }))
    .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
    .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_instance, "schedule-svc", "schedule-host", processId: 1))
    .AddSingleton(Options.Create(new ClaimWorkerOptions()))
    .AddSingleton(Options.Create(new TemporalOptions()))
    .AddSingleton<ILogger<PgScheduleManager>>(_log)
    .AddSingleton<IEphemeralModeResolver>(new Modes())
    .BuildServiceProvider());

  private async Task _startSweepAsync() {
    await using var services = new ServiceCollection()
      .AddSingleton<IScheduleManager>(_manager())
      .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_instance, "schedule-svc", "schedule-host", processId: 1))
      .BuildServiceProvider();
    await new IntegritySweepScheduler(
      services, Options.Create(new StreamIntegrityOptions { FullHistoryCompare = { Enabled = true, Schedule = "0 3 * * *" } }),
      NullLogger<IntegritySweepScheduler>.Instance).StartAsync(CancellationToken.None);
  }

  private Task _registerTheSweepAsTheEarlierReleaseAsync() => RegisterAsTheEarlierReleaseAsync(new ScheduleDefinition {
    Key = SWEEP_KEY,
    StreamId = _earlierSweepStream,
    Kind = RecurrenceKind.Cron,
    Cron = IntegritySweepScheduler.SplayCron("0 3 * * *", "schedule-svc"),
    EventType = TypeNameFormatter.Format(typeof(ScheduledIntegritySweep)),
    EventDataJson = "{}",
    AuthorityPrincipalId = _instance,
  });

  /// <summary>Makes the schedule due and claims it; returns the occurrence it stored.</summary>
  private async Task<Guid> _fireAsync(string? key = null) {
    key ??= _key;
    await MakeDueAsync(key);
    if (await ClaimAsync(_instance) != 1L) {
      throw new InvalidOperationException($"'{key}' did not fire");
    }
    return await ScalarAsync<Guid>("""
      SELECT r.occurrence_id FROM wh_schedule_runs r JOIN wh_schedules s USING (schedule_id)
      WHERE s.schedule_key = @key ORDER BY r.run_id DESC LIMIT 1
      """, (nameof(key), key));
  }

  /// <summary>The flags of the occurrence's outbox row and of its stored event; -1 for one that is not there.</summary>
  private async Task<(int Outbox, int Stored)> _flagsAsync(Guid occurrence) => (
    await ScalarAsync<int>("SELECT COALESCE((SELECT flags FROM wh_outbox WHERE message_id = @occurrence), -1)", (nameof(occurrence), occurrence)),
    await ScalarAsync<int>("SELECT COALESCE((SELECT flags FROM wh_event_store WHERE event_id = @occurrence), -1)", (nameof(occurrence), occurrence)));

  private Task _handleAsync(Guid occurrence) =>
    ExecuteAsync("SELECT complete_outbox_published(ARRAY[@occurrence]::uuid[])", (nameof(occurrence), occurrence));

  private async Task _maintainWithNoGraceAsync() {
    await ExecuteAsync("UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'ephemeral_rewind_grace_seconds'");
    await ExecuteAsync("SELECT count(*) FROM perform_maintenance()");
  }

  private Task<long> _bodiesAsync(Guid occurrence) =>
    ScalarAsync<long>("SELECT count(*) FROM wh_event_body WHERE event_id = @occurrence", (nameof(occurrence), occurrence));

  private Task<long> _deadLettersAsync() => ScalarAsync<long>("SELECT count(*) FROM wh_dead_letters");

  private sealed class Modes : IEphemeralModeResolver {
    public EphemeralInfo? Resolve(string clrTypeName) => clrTypeName switch {
      ONCE_CONSUMED => new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow),
      WITH_TTL => new EphemeralInfo(Destruction.AfterTtl, TransientStorage.PersistedRow, TtlSeconds: 3600),
      _ => null,
    };

    public EphemeralInfo? Resolve(Type type) => null;

    public bool IsEphemeral(string clrTypeName) => Resolve(clrTypeName) is not null;

    public bool IsEphemeral(Type type) => false;
  }

  private sealed class WarningLog : ILogger<PgScheduleManager> {
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        Warnings.Add(formatter(state, exception));
      }
    }
  }
}
