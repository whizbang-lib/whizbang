// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsRegistration.cs</code-under-test>
[Category("Shard3")]
[NotInParallel("ProtectedTypes and PerspectiveDocumentModels are process-wide")]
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
  public async Task TheWorker_ReconcilesEachInterval_LogsAFailedPass_AndStopsWithTheHostAsync() {
    var time = new FakeTimeProvider();
    var calls = 0;
    var logger = new ListLogger<PerspectiveProtectedFormsWorker>();
    var worker = new PerspectiveProtectedFormsWorker(_ => ++calls == 2 ? throw new InvalidOperationException("down") : Task.CompletedTask,
      TimeSpan.FromSeconds(30), time, logger);
    var passes = System.Threading.Channels.Channel.CreateUnbounded<bool>();
    worker.OnPassCompleted += ok => passes.Writer.TryWrite(ok);

    await worker.StartAsync(CancellationToken.None);
    var results = new List<bool>();
    for (var i = 0; i < 3; i++) {
      await _advanceUntilAsync(time, passes.Reader);
      results.Add(await passes.Reader.ReadAsync());
    }
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(results).IsEquivalentTo([true, false, true]);
    await Assert.That(logger.Records.Single(r => r.Level == LogLevel.Warning).Exception!.Message).IsEqualTo("down");
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task TheWorker_StoppedDuringAPass_EndsWithoutReportingItAsync() {
    var time = new FakeTimeProvider();
    var entered = new TaskCompletionSource();
    var worker = new PerspectiveProtectedFormsWorker(async ct => {
      entered.TrySetResult();
      await Task.Delay(Timeout.Infinite, ct);
    }, TimeSpan.FromSeconds(30), time, NullLogger<PerspectiveProtectedFormsWorker>.Instance);
    var reported = false;
    worker.OnPassCompleted += _ => reported = true;

    await worker.StartAsync(CancellationToken.None);
    while (!entered.Task.IsCompleted) {
      time.Advance(TimeSpan.FromSeconds(30));
      await Task.WhenAny(entered.Task, Task.Delay(10));
    }
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(reported).IsFalse();
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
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

  // --- helpers ----------------------------------------------------------------------------------

  private sealed record Probe(PerspectiveProtectedForms Forms, ProtectedPayloadLeases Leases, List<OperationRequest> Queued,
    ListLogger<PerspectiveProtectedForms> Logger);

  private Probe _forms(
      Guid instance, ProtectedStorage defaultStorage, bool queue = true, string? perspective = PERSPECTIVE, bool accepted = true) {
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher()) { DefaultProjectionStorage = defaultStorage };
    var queued = new List<OperationRequest>();
    var logger = new ListLogger<PerspectiveProtectedForms>();
    Func<OperationRequest, CancellationToken, Task<bool>> enqueue = (request, _) => {
      queued.Add(request);
      return Task.FromResult(accepted);
    };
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

  private static async Task _advanceUntilAsync(FakeTimeProvider time, System.Threading.Channels.ChannelReader<bool> passes) {
    while (passes.Count == 0) {
      time.Advance(TimeSpan.FromSeconds(30));
      await Task.WhenAny(passes.WaitToReadAsync().AsTask(), Task.Delay(10));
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
