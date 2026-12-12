// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// The driver's registration wires scheduled erasure (#3009): the catalog of pending erasures over the temporal engine's
/// schedules, and the registrar that puts the built-in receptor where a fired occurrence finds it. The receptor erases
/// through the service's eraser with the occurrence's selector, recorded as scheduled; with no key store it erases
/// nothing and says so.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ScheduledSubjectErasureReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresPendingSubjectErasureCatalog.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
[Category("Integration")]
[Category("Postgres")]
public class ScheduledSubjectErasureRegistrationTests : PostgresTestBase {
  private static readonly KeyValuePair<string, string>[] _noPerspectives = [];

  /// <summary>Keeps the receptor a registrar registers.</summary>
  private sealed class CapturingRegistry : IReceptorRegistry {
    public List<(IReceptor<ScheduledSubjectErasure> Receptor, LifecycleStage Stage)> Registered { get; } = [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage {
      if (receptor is IReceptor<ScheduledSubjectErasure> erasure) {
        Registered.Add((erasure, stage));
      }
    }

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>Records each selector it is asked to erase with.</summary>
  private sealed class RecordingEraser : ISubjectEraser {
    public List<(SubjectKeySelector Selector, bool DryRun)> Erased { get; } = [];

    public ValueTask<SubjectErasureResult> EraseManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
      Erased.Add((selector, dryRun));
      return ValueTask.FromResult(new SubjectErasureResult(dryRun, [], []));
    }

    public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
        Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }

  private ServiceCollection _driverServices() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddWhizbangPostgres(ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: false, _noPerspectives);
    return services;
  }

  [Test]
  public async Task TheDriver_RegistersTheCatalog_AndTheReceptorsRegistrar_OnceThroughBothOverloadsAsync() {
    var perspectiveEntries = _driverServices();
    var schemaSql = new ServiceCollection();
    schemaSql.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, perspectiveSchemaSql: null, configureOptions: null);
    await using var provider = perspectiveEntries.BuildServiceProvider();

    await Assert.That(_registrarCount(perspectiveEntries)).IsEqualTo(1);
    await Assert.That(_registrarCount(schemaSql)).IsEqualTo(1).Because("both registration overloads wire scheduled erasure");
    await Assert.That(provider.GetRequiredService<IPendingSubjectErasureCatalog>()).IsTypeOf<PostgresPendingSubjectErasureCatalog>();
  }

  [Test]
  public async Task TheRegistrar_PutsTheReceptorAtTheThreeStages_AndAFiredOccurrenceErasesThroughTheServicesEraserAsync() {
    var registry = new CapturingRegistry();
    var eraser = new RecordingEraser();
    var services = _driverServices();
    services.AddSingleton<IReceptorRegistry>(registry);
    services.AddSingleton<ISubjectEraser>(eraser);
    await using var provider = services.BuildServiceProvider();
    var registrar = provider.GetServices<IHostedService>().OfType<ScheduledSubjectErasureReceptorRegistrar>().Single();
    var subject = Guid.CreateVersion7();

    await registrar.StartAsync(CancellationToken.None);
    await registry.Registered[0].Receptor.HandleAsync(new ScheduledSubjectErasure(subject, DataClass.PersonalData, "Marketing"));
    var stopped = registrar.StopAsync(CancellationToken.None);

    await Assert.That(registry.Registered.Select(r => r.Stage)).IsEquivalentTo(
      [LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline]);
    var (selector, dryRun) = eraser.Erased.Single();
    await Assert.That(dryRun).IsFalse();
    await Assert.That(selector.Origin).IsEqualTo(SubjectErasureOrigin.Scheduled);
    await Assert.That(selector.Level).IsEqualTo(SubjectErasureLevel.Purpose);
    await Assert.That(selector.Subjects).IsEquivalentTo([subject]);
    await Assert.That(stopped.IsCompleted).IsTrue().Because("the registrar has nothing to stop");
  }

  [Test]
  public async Task WithNoRegistry_TheRegistrarDoesNothing_AndWithNoKeyStore_AFiredOccurrenceErasesNothingAsync() {
    await using var noRegistry = new ServiceCollection().BuildServiceProvider();
    var nullDefault = new ServiceCollection();
    nullDefault.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    await using var withNullDefault = nullDefault.BuildServiceProvider();
    var logger = NullLogger<ScheduledSubjectErasureReceptor>.Instance;
    var receptor = new ScheduledSubjectErasureReceptor(noRegistry.GetRequiredService<IServiceScopeFactory>(), logger);

    await new ScheduledSubjectErasureReceptorRegistrar(noRegistry, noRegistry.GetRequiredService<IServiceScopeFactory>(), logger)
      .StartAsync(CancellationToken.None);
    await new ScheduledSubjectErasureReceptorRegistrar(withNullDefault, withNullDefault.GetRequiredService<IServiceScopeFactory>(), logger)
      .StartAsync(CancellationToken.None);
    await receptor.HandleAsync(new ScheduledSubjectErasure(Guid.CreateVersion7(), null, null));

    await Assert.That(async () => await receptor.HandleAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheCatalog_ListsOnlyActiveScheduledErasures_SoonestFirst_InANamedSchemaAsync() {
    var catalog = new PostgresPendingSubjectErasureCatalog(_openAsync, "public");
    var alice = Guid.CreateVersion7();
    var bob = Guid.CreateVersion7();
    var later = new ScheduledSubjectErasure(alice, DataClass.PersonalData, null);
    var sooner = new ScheduledSubjectErasure(bob, null, null);
    var canceled = new ScheduledSubjectErasure(alice, DataClass.Financial, null);
    await using (var connection = await _openAsync(CancellationToken.None)) {
      foreach (var (target, days, status) in new[] { (later, 20, 0), (sooner, 10, 0), (canceled, 5, 3) }) {
        await using var insert = new NpgsqlCommand("""
          INSERT INTO wh_schedules (schedule_id, schedule_key, stream_id, next_fire_at, status, event_type, event_data)
          VALUES ($1, $2, $3, '2027-01-01T00:00:00Z'::timestamptz + make_interval(days => $4), $5, $6, $7::jsonb)
          """, connection);
        insert.Parameters.AddWithValue(SubjectErasureSchedule.IdOf(target));
        insert.Parameters.AddWithValue(SubjectErasureSchedule.KeyOf(target));
        insert.Parameters.AddWithValue(SubjectErasureSchedule.ControlStreamId);
        insert.Parameters.AddWithValue(days);
        insert.Parameters.AddWithValue((short)status);
        insert.Parameters.AddWithValue(SubjectErasureSchedule.EventType);
        insert.Parameters.AddWithValue(SubjectErasureSchedule.PayloadOf(target));
        await insert.ExecuteNonQueryAsync();
      }
      // Another schedule of the service, which is no erasure.
      await using var other = new NpgsqlCommand("""
        INSERT INTO wh_schedules (schedule_id, schedule_key, next_fire_at, status, event_type)
        VALUES (gen_random_uuid(), 'some-other-schedule', '2027-01-01T00:00:00Z', 0, 'Some.Other.Occurrence, Some.Assembly')
        """, connection);
      await other.ExecuteNonQueryAsync();
    }

    var all = await catalog.ListAsync(null);
    var ofAlice = await catalog.ListAsync(alice);
    var found = await catalog.FindAsync(SubjectErasureSchedule.IdOf(sooner));
    var canceledOne = await catalog.FindAsync(SubjectErasureSchedule.IdOf(canceled));

    await Assert.That(all.Select(p => p.Subject)).IsEquivalentTo([bob, alice]);
    await Assert.That(all[0].Subject).IsEqualTo(bob).Because("soonest first");
    await Assert.That(ofAlice).IsEquivalentTo([new PendingSubjectErasure(
      SubjectErasureSchedule.IdOf(later), alice, DataClass.PersonalData, null, new DateTimeOffset(2027, 1, 21, 0, 0, 0, TimeSpan.Zero))]);
    await Assert.That(found!.Subject).IsEqualTo(bob);
    await Assert.That(canceledOne).IsNull().Because("a canceled erasure is not pending");
    await Assert.That(() => new PostgresPendingSubjectErasureCatalog(null!)).Throws<ArgumentNullException>();
  }

  private async ValueTask<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static int _registrarCount(IServiceCollection services) =>
    services.Count(d => d.ServiceType == typeof(IHostedService)
      && d.ImplementationFactory is Func<IServiceProvider, ScheduledSubjectErasureReceptorRegistrar>);
}
