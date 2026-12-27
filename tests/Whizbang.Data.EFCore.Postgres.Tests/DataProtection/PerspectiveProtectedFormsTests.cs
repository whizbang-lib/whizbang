// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// #3186: the stored form of each protected perspective member, reconciled by each instance. A member whose storage
/// changed (here through the service default) is queried as ciphertext and its perspective's rebuild is queued, under
/// the protected-storage requester, on the service's rebuild queue; a whole rebuild settles it, and the query guards read
/// it as plaintext again. An instance still writing plaintext learns of another instance's change toward ciphertext when
/// it next reconciles, and stops querying the member in the database.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedForms.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsStartupStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ProtectedStorageChangeOptions.cs</code-under-test>
[Category("Shard3")]
public class PerspectiveProtectedFormsTests : EFCoreTestBase {
  private const string TABLE = "wh_per_protected_forms_model";
  private const string PERSPECTIVE = "Test.ProtectedFormsPerspective";
  private static readonly Guid _a = Guid.Parse("019a3186-0000-7000-8000-0000000001a1");
  private static readonly Guid _b = Guid.Parse("019a3186-0000-7000-8000-0000000001b2");

  /// <summary>A protected perspective model whose only protected member takes the service default.</summary>
  private sealed class FormsModel;

  static PerspectiveProtectedFormsTests() {
    ProtectedTypes.RegisterDocument(typeof(FormsModel), _ => [null], ["Id"], [new ProtectedMember("Email", "PersonalData", null, 0)]);
    PerspectiveDocumentModels.Register(TABLE, typeof(FormsModel));
  }

  [Test]
  public async Task Reconcile_ADefaultChangedToPlaintext_ConvertsTheMember_QueuesItsRebuild_AndIsGuardedAsCiphertextAsync() {
    await _tableAsync(withRow: true);
    var before = _forms(_a, ProtectedStorage.Ciphertext);
    var beforeOutcome = await before.Forms.ReconcileAsync(CancellationToken.None);

    var after = _forms(_a, ProtectedStorage.Plaintext);
    var outcome = await after.Forms.ReconcileAsync(CancellationToken.None);

    await Assert.That(beforeOutcome.Queued).IsEqualTo(0);
    await Assert.That(before.Leases.Conversions.IsUnsettled(typeof(FormsModel), "Email")).IsFalse();
    await Assert.That(outcome.Queued).IsEqualTo(1);
    await Assert.That(outcome.Unsettled).IsGreaterThanOrEqualTo(1);
    await Assert.That(outcome.Members).IsGreaterThanOrEqualTo(1);
    await Assert.That(after.Leases.Conversions.IsUnsettled(typeof(FormsModel), "Email")).IsTrue()
      .Because("rows written before the change still hold the envelope");
    var request = after.Queued.Single();
    await Assert.That(request.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(request.Mode).IsEqualTo(RebuildMode.BlueGreen);
    await Assert.That(request.StreamIds).IsNull().Because("every row is rewritten");
    await Assert.That(request.Origin.RequestedBy).IsEqualTo(OperationRequesters.PROTECTED_STORAGE);
    await Assert.That(request.OperationId).IsEqualTo(OperationIds.ForRebuild(request.Origin.RequestId!.Value, PERSPECTIVE));
  }

  [Test]
  public async Task Begin_ThenAWholeRebuild_SettlesTheMember_AndTheGuardsQueryItAsPlaintextAgainAsync() {
    await _tableAsync(withRow: true);
    await _forms(_a, ProtectedStorage.Ciphertext).Forms.ReconcileAsync(CancellationToken.None);
    var after = _forms(_a, ProtectedStorage.Plaintext);
    await after.Forms.ReconcileAsync(CancellationToken.None);

    var other = await after.Forms.BeginAsync("Test.SomeOtherPerspective", CancellationToken.None);
    var settle = await after.Forms.BeginAsync(PERSPECTIVE, CancellationToken.None);
    await settle!(CancellationToken.None);
    var again = await after.Forms.BeginAsync(PERSPECTIVE, CancellationToken.None);

    await Assert.That(other is null).IsTrue();
    await Assert.That(after.Leases.Conversions.IsUnsettled(typeof(FormsModel), "Email")).IsFalse();
    await Assert.That(again is null).IsTrue().Because("nothing waits on the next rebuild");
    await Assert.That(after.Logger.Records.Any(r => r.Message.Contains("1 of 1 protected member(s) are settled"))).IsTrue();
  }

  [Test]
  public async Task Begin_ByAnInstanceWritingAnotherForm_SettlesNothingAsync() {
    await _tableAsync(withRow: true);
    var plaintext = _forms(_a, ProtectedStorage.Plaintext);
    await plaintext.Forms.ReconcileAsync(CancellationToken.None);

    var stale = await _forms(_b, ProtectedStorage.Ciphertext).Forms.BeginAsync(PERSPECTIVE, CancellationToken.None);

    await Assert.That(stale is null).IsTrue().Because("a rebuild by an instance that writes ciphertext rewrites nothing into plaintext");
  }

  [Test]
  public async Task Refresh_AnInstanceStillWritingPlaintext_StopsQueryingTheMember_OnceAnotherRecordsCiphertextAsync() {
    await _tableAsync(withRow: false);
    await _heartbeatAsync(_a);
    await _heartbeatAsync(_b);
    var old = _forms(_a, ProtectedStorage.Plaintext);
    await old.Forms.ReconcileAsync(CancellationToken.None);
    var queryableBefore = !old.Leases.Conversions.IsUnsettled(typeof(FormsModel), "Email");

    await _forms(_b, ProtectedStorage.Ciphertext).Forms.ReconcileAsync(CancellationToken.None);
    await old.Forms.ReconcileAsync(CancellationToken.None);

    await Assert.That(queryableBefore).IsTrue();
    await Assert.That(old.Leases.Conversions.IsUnsettled(typeof(FormsModel), "Email")).IsTrue()
      .Because("the newer instance writes the envelope, which the database must never project or filter as plaintext");
  }

  [Test]
  public async Task Refresh_AndBegin_PassOverARecordOfATableOrMemberThisInstanceDoesNotHaveAsync() {
    await _tableAsync(withRow: false);
    var forms = _forms(_a, ProtectedStorage.Ciphertext);
    await forms.Forms.ReconcileAsync(CancellationToken.None);
    await _execAsync($"""
      INSERT INTO wh_perspective_protected_forms (table_name, member_name, form, settled_at) VALUES
        ('wh_per_no_such_model', 'Email', 1, NULL), ('{TABLE}', 'RemovedMember', 1, NULL)
      """);

    var unsettled = await forms.Forms.RefreshAsync(CancellationToken.None);
    var begun = await forms.Forms.BeginAsync(PERSPECTIVE, CancellationToken.None);

    await Assert.That(forms.Leases.Conversions.Unsettled.Where(u => u.Model == typeof(FormsModel))).IsEmpty();
    await Assert.That(unsettled).IsEqualTo(forms.Leases.Conversions.Unsettled.Count);
    await Assert.That(begun is null).IsTrue().Because("a member the model no longer declares is nothing a rebuild here settles");
  }

  [Test]
  public async Task Reconcile_WithNoQueue_OrNoPerspectiveForTheTable_QueuesNothing_AndSaysSoAsync() {
    await _tableAsync(withRow: true);
    var noQueue = _forms(_a, ProtectedStorage.Plaintext, queue: false);
    var queued = await noQueue.Forms.ReconcileAsync(CancellationToken.None);
    await _execAsync("DELETE FROM wh_perspective_protected_forms");
    var noPerspective = _forms(_a, ProtectedStorage.Plaintext, perspective: null);
    var none = await noPerspective.Forms.ReconcileAsync(CancellationToken.None);
    await _execAsync("DELETE FROM wh_perspective_protected_forms");
    var refusing = _forms(_a, ProtectedStorage.Plaintext, accepted: false);
    var refused = await refusing.Forms.ReconcileAsync(CancellationToken.None);

    await Assert.That(queued.Queued).IsEqualTo(0);
    await Assert.That(none.Queued).IsEqualTo(0);
    await Assert.That(noPerspective.Queued).IsEmpty();
    await Assert.That(refused.Queued).IsEqualTo(0).Because("a queue that did not take the rebuild did not queue it");
    await Assert.That(refusing.Queued).Count().IsEqualTo(1);
    foreach (var logger in new[] { noQueue.Logger, noPerspective.Logger, refusing.Logger }) {
      await Assert.That(logger.Records.Any(r => r.Level == LogLevel.Warning && r.Message.Contains(TABLE))).IsTrue();
    }
  }

  [Test]
  public async Task TheStartupStep_ReconcilesAfterTheMigrations_BeforeTheInstanceServes_AndSaysWhatItDidAsync() {
    await _tableAsync(withRow: true);
    var forms = _forms(_a, ProtectedStorage.Plaintext);
    var step = new PerspectiveProtectedFormsStartupStep(() => forms.Forms);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(step.Descriptor.Name).IsEqualTo(PerspectiveProtectedFormsStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE]);
    await Assert.That(step.Descriptor.Blocking).IsTrue();
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).Contains("1 rebuild(s) queued");
  }

  [Test]
  public async Task Registration_WiresTheStepTheWorkerAndTheSettlement_ToOneFormsAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddSingleton(new PostgresArchiveConnection(async ct => await _openAsync(ct), null));
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_a, "test", "test-host", 1));
    PerspectiveProtectedFormsRegistration.Register(services);
    PerspectiveProtectedFormsRegistration.Register(services);
    await using var provider = services.BuildServiceProvider();

    var forms = provider.GetRequiredService<PerspectiveProtectedForms>();

    await Assert.That(provider.GetServices<IPerspectiveRewriteSettlement>().Single()).IsSameReferenceAs(forms);
    await Assert.That(provider.GetServices<IStartupStep>().OfType<PerspectiveProtectedFormsStartupStep>()).Count().IsEqualTo(1);
    await Assert.That(provider.GetServices<IHostedService>().OfType<StartupStageGatedService<PerspectiveProtectedFormsWorker>>())
      .Count().IsEqualTo(1).Because("registered twice, hosted once");
    await _tableAsync(withRow: false);
    var outcome = await provider.GetServices<IStartupStep>().OfType<PerspectiveProtectedFormsStartupStep>().Single()
      .ExecuteAsync(CancellationToken.None);
    await Assert.That(outcome.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  public async Task Registration_QueuesOnTheServicesRebuildQueue_AndReadsItsPerspectivesAsync() {
    var request = new OperationRequest(Guid.CreateVersion7(), PERSPECTIVE, RebuildMode.BlueGreen, null,
      new RebuildOrigin(Guid.CreateVersion7(), RebuildTrigger.Migration, OperationRequesters.PROTECTED_STORAGE));
    await using var none = new ServiceCollection().BuildServiceProvider();
    var ledger = new PgOperationLedger(new PostgresArchiveConnection(async ct => await _openAsync(ct), null),
      new ServiceInstanceProvider(_a, "test", "test-host", 1));
    var services = new ServiceCollection();
    services.AddSingleton(new RebuildBackgroundQueue(ledger));
    await using var withQueue = services.BuildServiceProvider();

    var withoutAQueue = await PerspectiveProtectedFormsRegistration.EnqueueOn(none)(request, CancellationToken.None);
    var onTheQueue = await PerspectiveProtectedFormsRegistration.EnqueueOn(withQueue)(request, CancellationToken.None);
    var perspectives = PerspectiveProtectedFormsRegistration.PerspectivesOf(withQueue.GetRequiredService<IServiceScopeFactory>())();

    await Assert.That(withoutAQueue).IsFalse();
    await Assert.That(onTheQueue).IsTrue();
    var recorded = (await ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(recorded.State).IsEqualTo(OperationState.Requested).Because("the background rebuild worker claims it from the ledger");
    await Assert.That(recorded.RequestedBy).IsEqualTo(OperationRequesters.PROTECTED_STORAGE);
    await Assert.That(perspectives.Select(p => p.Table)).DoesNotContain(TABLE)
      .Because("this probe's model is registered by no perspective of the service");
  }

  [Test]
  public async Task Registration_WithNothingConfigured_ChecksEveryThirtySeconds_AndRetriesAfterFiveMinutesAsync() {
    // #3298: the defaults a service that sets nothing keeps, read off the worker's armed timer and the reconcile's delay.
    var time = new ArmRecordingTimeProvider();
    await using var provider = _registered(time);
    var (worker, passes) = await _startedWorkerAsync(provider);

    var armed = await time.NextArmedAsync();
    time.Advance(armed);
    var reconciled = await _nextPassAsync(passes);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(armed).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(reconciled).IsTrue();
    await Assert.That(PerspectiveProtectedFormsRegistration.SetupOf(provider).RetryAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  public async Task Registration_AConfiguredCheckInterval_IsTheIntervalTheWorkerWaitsBetweenPassesAsync() {
    // #3298: the configured interval reaches the worker's clock: its wait is armed for 7 seconds, and advancing the clock
    // by exactly that runs a pass, twice over.
    var time = new ArmRecordingTimeProvider();
    await using var provider = _registered(time, ("Whizbang:DataProtection:StorageChange:CheckInterval", "00:00:07"));
    var (worker, passes) = await _startedWorkerAsync(provider);

    List<TimeSpan> armed = [];
    List<bool> reconciled = [];
    for (var i = 0; i < 2; i++) {
      var wait = await time.NextArmedAsync();
      armed.Add(wait);
      time.Advance(wait);
      reconciled.Add(await _nextPassAsync(passes));
    }
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(reconciled).IsEquivalentTo([true, true]);

    await Assert.That(armed).IsEquivalentTo([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)]);
  }

  [Test]
  public async Task Registration_AConfiguredRetryDelay_IsTheDelayTheReconcileQueuesAnotherRebuildAfterAsync() {
    // #3298: an unsettled table whose last rebuild was queued an hour ago and is not in the ledger (ended). With the
    // default 5 minutes the reconcile queues another; with 2 hours configured it does not. The record is backdated on the
    // database's clock, the clock the delay is measured on, so nothing waits.
    await _tableAsync(withRow: true);
    var plaintext = ("Whizbang:DataProtection:DefaultProjectionStorage", "Plaintext");
    await using var configured = _registered(new ArmRecordingTimeProvider(), plaintext,
      ("Whizbang:DataProtection:StorageChange:RetryAfter", "02:00:00"));
    await using var defaulted = _registered(new ArmRecordingTimeProvider(), plaintext);
    var queuedByConfigured = new List<OperationRequest>();
    var queuedByDefault = new List<OperationRequest>();
    var withDelayConfigured = _probeOver(configured, queuedByConfigured);
    var withDefaultDelay = _probeOver(defaulted, queuedByDefault);

    var first = await withDelayConfigured.ReconcileAsync(CancellationToken.None);
    await _execAsync($"UPDATE wh_perspective_protected_forms SET rebuild_requested_at = clock_timestamp() - INTERVAL '1 hour' WHERE table_name = '{TABLE}'");
    var withinTheConfiguredDelay = await withDelayConfigured.ReconcileAsync(CancellationToken.None);
    var pastTheDefaultDelay = await withDefaultDelay.ReconcileAsync(CancellationToken.None);

    await Assert.That(first.Queued).IsEqualTo(1);
    await Assert.That(withinTheConfiguredDelay.Queued).IsEqualTo(0).Because("an hour is within the 2 hours configured");
    await Assert.That(queuedByConfigured).Count().IsEqualTo(1);
    await Assert.That(pastTheDefaultDelay.Queued).IsEqualTo(1).Because("an hour is past the default 5 minutes");
    await Assert.That(queuedByDefault).Count().IsEqualTo(1);
  }

  [Test]
  [Arguments("Whizbang:DataProtection:StorageChange:CheckInterval")]
  [Arguments("Whizbang:DataProtection:StorageChange:RetryAfter")]
  public async Task Registration_ANonPositiveSetting_FailsStart_NamingItAsync(string key) {
    // #3298: the worker and the forms are built when the host starts; a zero setting fails that, naming the key.
    await using var provider = _registered(new ArmRecordingTimeProvider(), (key, "00:00:00"));

    await Assert.That(() => provider.GetServices<IHostedService>().ToList())
      .Throws<InvalidOperationException>().WithMessageContaining(key);
    await Assert.That(() => provider.GetRequiredService<PerspectiveProtectedForms>())
      .Throws<InvalidOperationException>().WithMessageContaining(key);
  }

  // --- helpers ----------------------------------------------------------------------------------

  private static CancellationTokenSource _deadline() => new(TimeSpan.FromSeconds(30));

  // The registration as a driver makes it, over this test's database, on the given clock and configuration.
  private ServiceProvider _registered(TimeProvider time, params (string Key, string Value)[] settings) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddSingleton(time);
    services.AddSingleton(new PostgresArchiveConnection(async ct => await _openAsync(ct), null));
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(_a, "test", "test-host", 1));
    PerspectiveProtectedFormsRegistration.Register(services);
    return services.BuildServiceProvider();
  }

  // The worker the registration hosts, started, with each pass it reports.
  private static async Task<(PerspectiveProtectedFormsWorker Worker, Channel<bool> Passes)> _startedWorkerAsync(IServiceProvider provider) {
    var worker = provider.GetServices<IHostedService>().OfType<StartupStageGatedService<PerspectiveProtectedFormsWorker>>().Single().Inner;
    var passes = Channel.CreateUnbounded<bool>();
    worker.OnPassCompleted += ok => passes.Writer.TryWrite(ok);
    await worker.StartAsync(CancellationToken.None);
    return (worker, passes);
  }

  // The next pass the worker reports; the deadline only bounds a pass that never comes.
  private static async Task<bool> _nextPassAsync(Channel<bool> passes) {
    using var deadline = _deadline();
    return await passes.Reader.ReadAsync(deadline.Token);
  }

  // The registration's forms, with this probe's perspective and a queue that records what it is handed: everything else,
  // the retry delay among it, is what the registration set up.
  private static PerspectiveProtectedForms _probeOver(IServiceProvider provider, List<OperationRequest> queued) =>
    new(PerspectiveProtectedFormsRegistration.SetupOf(provider) with {
      Perspectives = () => [(PERSPECTIVE, TABLE, typeof(FormsModel))],
      Enqueue = (request, ct) => {
        ct.ThrowIfCancellationRequested();
        queued.Add(request);
        return Task.FromResult(true);
      },
    });

  // A fake clock that reports the due time of each timer armed on it, so a test advances it only once the worker waits,
  // and by exactly what the worker waits for.
  private sealed class ArmRecordingTimeProvider : FakeTimeProvider {
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    public async Task<TimeSpan> NextArmedAsync() {
      using var deadline = _deadline();
      return await _armed.Reader.ReadAsync(deadline.Token);
    }
  }

  private sealed record Probe(PerspectiveProtectedForms Forms, ProtectedPayloadLeases Leases, List<OperationRequest> Queued,
    ListLogger<PerspectiveProtectedForms> Logger);

  private Probe _forms(
      Guid instance, ProtectedStorage defaultStorage, bool queue = true, string? perspective = PERSPECTIVE, bool accepted = true) {
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher()) { DefaultProjectionStorage = defaultStorage };
    var queued = new List<OperationRequest>();
    var logger = new ListLogger<PerspectiveProtectedForms>();
    Task<bool> enqueue(OperationRequest request, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      queued.Add(request);
      return Task.FromResult(accepted);
    }
    var forms = new PerspectiveProtectedForms(new PerspectiveProtectedForms.Setup(
      async ct => await _openAsync(ct), null, instance, leases,
      () => perspective is null ? [] : [(perspective, TABLE, typeof(FormsModel))],
      queue ? enqueue : null,
      TimeSpan.FromHours(1), logger));
    return new Probe(forms, leases, queued, logger);
  }

  /// <summary>Keeps what was logged.</summary>
  private sealed class ListLogger<T> : ILogger<T> {
    public List<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (Records) {
        Records.Add((logLevel, formatter(state, exception), exception));
      }
    }
  }

  private async Task _tableAsync(bool withRow) {
    await _execAsync($"CREATE TABLE IF NOT EXISTS {TABLE} (id UUID PRIMARY KEY, data JSONB)");
    if (withRow) {
      await _execAsync($"INSERT INTO {TABLE} (id) VALUES (gen_random_uuid())");
    }
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken = default) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private async Task _execAsync(string sql) {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task _heartbeatAsync(Guid instance) {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, @mode)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("mode", InstanceConnectionModes.POOLED);
    await cmd.ExecuteNonQueryAsync();
  }
}
