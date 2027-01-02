// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Issue #3021: the Dapper schema initializer reconciles <c>wh_message_associations</c> for standard perspectives,
/// no-rewind-floor ephemeral markers, and collective routing associations, tracking a content hash in
/// <c>wh_schema_migrations</c> so unchanged starts skip reconciliation and changed handlers or Apply methods re-sync.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPerspectiveAssociations.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStartupAssessment.cs</code-under-test>
[Category("Integration")]
public class DapperPerspectiveAssociationTests : PostgresTestBase {
  private const string SERVICE = "Sample.App";
  private const string ORDER_TABLE = "wh_per_assoc_order";
  private const string ORDER_CREATED = "Sample.Contracts.OrderCreated, Sample.Contracts";
  private const string ORDER_UPDATED = "Sample.Contracts.OrderUpdated, Sample.Contracts";
  private const string ORDER_CANCELLED = "Sample.Contracts.OrderCancelled, Sample.Contracts";
  private const string NESTED_EVENT = "Sample.Contracts.Nesting+ItemAdded, Sample.Contracts";
  private const string COLLECTIVE_ARCHIVE = "Sample.Contracts.ArchiveJobsCollective, Sample.Contracts";
  private const string COLLECTIVE_PURGE = "Sample.Contracts.PurgeJobsCollective, Sample.Contracts";

  private static readonly KeyValuePair<string, string>[] _orderEntries = [
    new("Order", $$"""
      CREATE TABLE IF NOT EXISTS {{ORDER_TABLE}} (
        id UUID NOT NULL PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL DEFAULT '{}'::jsonb,
        scope JSONB NOT NULL DEFAULT '{}'::jsonb,
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        version INTEGER NOT NULL DEFAULT 1
      );
      """),
  ];

  [Test]
  public async Task Initializer_WithStandardAndNestedPerspectives_RegistersMessageAssociationsAsync() {
    var registry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED, ORDER_UPDATED]) {
          ServiceName = SERVICE,
        },
      new PerspectiveRegistrationInfo(
        "Sample.App.Nesting+NestedOrderPerspective",
        "global::Sample.App.Nesting.NestedOrderPerspective",
        "global::Sample.App.Nesting+NestedOrderModel",
        [NESTED_EVENT]) {
          ServiceName = SERVICE,
        },
    ]);

    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = registry,
    };

    await initializer.InitializeSchemaAsync();

    var rows = await _associationsForServiceAsync(SERVICE);
    await Assert.That(rows).IsEquivalentTo([
      (ORDER_CREATED, "perspective", "Sample.App.OrderPerspective"),
      (ORDER_UPDATED, "perspective", "Sample.App.OrderPerspective"),
      (NESTED_EVENT, "perspective", "Sample.App.Nesting+NestedOrderPerspective"),
    ]);

    var ledgerRow = await _ledgerRowAsync($"associations:{SERVICE}");
    await Assert.That(ledgerRow.HasValue).IsTrue();
    await Assert.That(ledgerRow!.Value.Status).IsEqualTo(1);
  }

  [Test]
  public async Task Initializer_WithEphemeralOnlyPerspective_RegistersNoRewindFloorMarkerAsync() {
    const string transientEvent = "Sample.Contracts.TransientPing, Sample.Contracts";
    const string auditEvent = "Sample.Contracts.TransientAudit, Sample.Contracts";
    var registry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.EphemeralOnlyPerspective",
        "global::Sample.App.EphemeralOnlyPerspective",
        "global::Sample.App.EphemeralModel",
        [transientEvent]) {
          ServiceName = SERVICE,
          KeepsNoRewindFloor = true,
        },
      new PerspectiveRegistrationInfo(
        "Sample.App.AuditEphemeralPerspective",
        "global::Sample.App.AuditEphemeralPerspective",
        "global::Sample.App.AuditEphemeralModel",
        [auditEvent]) {
          ServiceName = SERVICE,
          KeepsNoRewindFloor = true,
        },
    ]);

    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = registry,
    };

    await initializer.InitializeSchemaAsync();

    var rows = await _associationsForServiceAsync(SERVICE);
    await Assert.That(rows).IsEquivalentTo([
      (transientEvent, "perspective", "Sample.App.EphemeralOnlyPerspective"),
      (auditEvent, "perspective", "Sample.App.AuditEphemeralPerspective"),
      ("Sample.App.AuditEphemeralPerspective", EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE, "Sample.App.AuditEphemeralPerspective"),
      ("Sample.App.EphemeralOnlyPerspective", EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE, "Sample.App.EphemeralOnlyPerspective"),
    ]);
  }

  [Test]
  public async Task Initializer_WhenAssociationsUnchanged_SkipsReconciliationAndReportsCurrentAsync() {
    var registry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED]) {
          ServiceName = SERVICE,
        },
    ]);

    var first = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = registry,
    };
    await first.InitializeSchemaAsync();

    await _execAsync(
      "UPDATE wh_message_associations SET updated_at = '2001-01-01T00:00:00Z' WHERE service_name = @service",
      new { service = SERVICE });

    var second = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = registry,
    };
    await Assert.That(await second.IsCurrentAsync()).IsTrue();
    await second.InitializeSchemaAsync();

    await using var conn = new NpgsqlConnection(ConnectionString);
    var updatedAt = await conn.QuerySingleAsync<DateTimeOffset>(
      "SELECT updated_at FROM wh_message_associations WHERE service_name = @service AND target_name = 'Sample.App.OrderPerspective'",
      new { service = SERVICE });
    await Assert.That(updatedAt.Year).IsEqualTo(2001)
      .Because("an identical association hash skips register_message_associations");
  }

  [Test]
  public async Task Initializer_WhenAppliedEventsChangeWithoutDdlChange_ReSyncsDeletesOrphansAndTracksReversalAsync() {
    var v1 = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED, ORDER_UPDATED]) {
          ServiceName = SERVICE,
        },
    ]);
    var v2 = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED, ORDER_CANCELLED]) {
          ServiceName = SERVICE,
        },
    ]);

    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = v1,
    }.InitializeSchemaAsync();

    var second = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = v2,
    };
    await Assert.That(await second.IsCurrentAsync()).IsFalse()
      .Because("adding/removing an Apply changes the association hash even when table DDL is identical");

    await second.InitializeSchemaAsync();
    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
      (ORDER_CREATED, "perspective", "Sample.App.OrderPerspective"),
      (ORDER_CANCELLED, "perspective", "Sample.App.OrderPerspective"),
    ]);
    await Assert.That(await second.IsCurrentAsync()).IsTrue();

    // Reverting to v1 restores an earlier content hash and records the reversible policy on wh_schema_migrations.
    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = v1,
    }.InitializeSchemaAsync();

    await using var conn = new NpgsqlConnection(ConnectionString);
    var reversal = await conn.QuerySingleOrDefaultAsync<string?>(
      "SELECT reversal FROM wh_schema_migrations WHERE file_name = @fileName",
      new { fileName = $"associations:{SERVICE}" });
    await Assert.That(reversal).IsEqualTo("reversible");
  }

  [Test]
  public async Task Initializer_WithCollectiveHandlersAndServiceInstance_RegistersCollectiveAndGateAndReSyncsAsync() {
    var emptyRegistry = new FixedRunnerRegistry([]);
    var servicesV1 = _serviceProvider([COLLECTIVE_ARCHIVE]);
    var servicesV2 = _serviceProvider([COLLECTIVE_PURGE]);
    var instance = new TestServiceInstance(Guid.NewGuid(), SERVICE);

    var first = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = emptyRegistry,
      Services = servicesV1,
      Instance = instance,
    };
    var contentV1 = first.DefinedContent("public");
    await first.InitializeSchemaAsync();

    await Assert.That(contentV1.ContainsKey($"associations:{SERVICE}")).IsTrue();
    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
      (COLLECTIVE_ARCHIVE, "collective", "__collective__"),
      ("__collective__", "collective_gate", "__collective__"),
    ]);

    var second = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = emptyRegistry,
      Services = servicesV2,
      Instance = instance,
    };
    var contentV2 = second.DefinedContent("public");
    await Assert.That(contentV2[$"associations:{SERVICE}"]).IsNotEqualTo(contentV1[$"associations:{SERVICE}"]);
    await Assert.That(await second.IsCurrentAsync()).IsFalse();

    await second.InitializeSchemaAsync();
    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
      (COLLECTIVE_PURGE, "collective", "__collective__"),
      ("__collective__", "collective_gate", "__collective__"),
    ]);
  }

  [Test]
  public async Task Initializer_WhenPerspectiveHasNoEventsAndNoFloor_ReconcilesEmptyArrayWithoutErrorAsync() {
    var registry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.EmptyPerspective",
        "global::Sample.App.EmptyPerspective",
        "global::Sample.App.EmptyModel",
        []) {
          ServiceName = SERVICE,
        },
    ]);

    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = registry,
    };

    await initializer.InitializeSchemaAsync();

    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEmpty();
    await Assert.That(await initializer.IsCurrentAsync()).IsTrue();
  }

  [Test]
  public async Task Assessor_WhenAssociationsAppliedByNewerAppVersion_TreatsLedgerEntryAsApplicationChangeAsync() {
    var olderRegistry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED]) {
          ServiceName = SERVICE,
        },
    ]);
    var newerRegistry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED, ORDER_UPDATED]) {
          ServiceName = SERVICE,
        },
    ]);

    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = olderRegistry,
      LedgerApplicationVersion = "1.0.0",
    }.InitializeSchemaAsync();

    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = newerRegistry,
      LedgerApplicationVersion = "2.0.0",
    }.InitializeSchemaAsync();

    var assessor = new DapperPostgresStartupAssessor(
      ConnectionString,
      () => new PostgresSchemaInitializer(ConnectionString, _orderEntries) { PerspectiveRunnerRegistry = olderRegistry },
      applicationVersion: "1.0.0",
      instanceId: null,
      SchemaGateOverrides.None);

    var assessment = await assessor.AssessAsync(CancellationToken.None);
    await Assert.That(assessment.Platform).IsNotNull();
    await Assert.That(assessment.Platform!.Verdict).IsEqualTo(StartupVerdict.Serve)
      .Because("associations:* is classified as an application change, not a framework/platform change");
    await Assert.That(assessment.Application).IsNotNull();
    await Assert.That(assessment.Application!.Verdict).IsEqualTo(StartupVerdict.Migrate);
    await Assert.That(assessment.Application.Rollback).IsNotNull();
    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.Migrate);
  }

  [Test]
  public async Task Initializer_WithFanOutEntryAndNoFloorOnlyPerspective_FormatsJsonCleanlyAsync() {
    // Also locks: empty ServiceName falling back to Instance.ServiceName / "Whizbang", fan-out routes, and failing SQL recording.
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveFanOutRegistry>(new FixedFanOutRegistry([
      new PerspectiveFanOutEntry(
        typeof(TurnkeyOrderModel),
        typeof(TurnkeyOrderModel),
        typeof(TurnkeyOrderCreated),
        "OrderId",
        "order_id",
        static (_, _) => throw new InvalidOperationException("not applied"),
        (System.Linq.Expressions.Expression<Func<TurnkeyOrderModel, object?>>)(m => m.Status)),
    ]));
    await using var sp = services.BuildServiceProvider();

    var noEventsNoFloorRegistry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.EphemeralNoEvents",
        "global::Sample.App.EphemeralNoEvents",
        "global::Sample.App.EphemeralNoEventsModel",
        []) {
          ServiceName = "",
          KeepsNoRewindFloor = true,
        },
    ]);

    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = noEventsNoFloorRegistry,
      Services = sp,
    };

    await initializer.InitializeSchemaAsync();
    var rows = await _associationsForServiceAsync("Whizbang");
    await Assert.That(rows).IsEquivalentTo([
      ("Sample.App.EphemeralNoEvents", EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE, "Sample.App.EphemeralNoEvents"),
      (TypeNameFormatter.Format(typeof(TurnkeyOrderCreated)), "perspective", "__collective__"),
      ("__collective__", EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE, "__collective__"),
    ]);

    // Collective handlers with null Instance produce no collective-only batch (no service name).
    var noInstanceBatches = DapperPerspectiveAssociations.BuildBatches(
      new FixedRunnerRegistry([]),
      _serviceProvider([COLLECTIVE_ARCHIVE]),
      instance: null);
    await Assert.That(noInstanceBatches).IsEmpty();
  }

  [Test]
  public async Task Initializer_WithNullRegistryAndNoCollectiveRoutes_SkipsAssociationReconciliationAsync() {
    await Assert.That(DapperPerspectiveAssociations.BuildBatches(null, null, null)).IsEmpty();

    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries);
    await initializer.InitializeSchemaAsync();

    var ledgerRow = await _ledgerRowAsync($"associations:{SERVICE}");
    await Assert.That(ledgerRow.HasValue).IsFalse();
  }

  [Test]
  public async Task Initializer_WhenAssociationReconciliationFails_RollsBackAndRecordsFailureAsync() {
    var v1 = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED]) {
          ServiceName = SERVICE,
        },
    ]);
    var v2 = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(
        "Sample.App.OrderPerspective",
        "global::Sample.App.OrderPerspective",
        "global::Sample.App.OrderModel",
        [ORDER_CREATED, ORDER_UPDATED]) {
          ServiceName = SERVICE,
        },
    ]);

    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = v1,
    }.InitializeSchemaAsync();

    // Migrations are already applied with current hashes, so dropping register_message_associations
    // causes only the changed v2 association step to fail mid-transaction.
    await _execAsync("DROP FUNCTION register_message_associations(jsonb, varchar);");

    var failedInitializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = v2,
    };
    await Assert.That(async () => await failedInitializer.InitializeSchemaAsync())
      .Throws<PostgresException>();

    var rows = await _associationsForServiceAsync(SERVICE);
    await Assert.That(rows).IsEquivalentTo([
      (ORDER_CREATED, "perspective", "Sample.App.OrderPerspective"),
    ]);

    var ledgerRow = await _ledgerRowAsync($"associations:{SERVICE}");
    await Assert.That(ledgerRow.HasValue).IsTrue();
    await Assert.That(ledgerRow!.Value.Status).IsEqualTo(-1);
  }

  [Test]
  public async Task AddWhizbangPostgres_SchemaSqlOverload_AssessAsyncWiresRegistryAndServicesIntoInitializerAsync() {
    await new PostgresSchemaInitializer(ConnectionString, perspectiveSchemaSql: null).InitializeSchemaAsync();

    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbang();
    services.AddWhizbangPostgres(
      ConnectionString,
      global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: true,
      perspectiveSchemaSql: null);

    await using var provider = services.BuildServiceProvider();
    var assessor = provider.GetRequiredService<IStartupAssessor>();
    var assessment = await assessor.AssessAsync(CancellationToken.None);
    await Assert.That(assessment).IsNotNull();
  }

  /// <summary>
  /// A renamed type is not a removed one: its former name stays associated, so the work queued under it survives the
  /// start and an older sender's events are still queued. A handler removed in the same release is still cleaned up.
  /// </summary>
  [Test]
  public async Task Initializer_WhenAnAppliedEventIsRenamed_KeepsItsFormerNameAndTheWorkQueuedUnderItAsync() {
    const string perspective = "Sample.App.OrderPerspective";
    const string former = "Sample.Contracts.OrderPlacedBeforeTheRename";
    var current = TypeNameFormatter.Format(typeof(OrderPlacedAfterTheRename));
    var stored = TypeNameFormatter.FormatFormerName(typeof(OrderPlacedAfterTheRename), former);
    static FixedRunnerRegistry applying(params string[] events) => new([
      new PerspectiveRegistrationInfo(perspective, "global::Sample.App.OrderPerspective", "global::Sample.App.OrderModel", events) {
        ServiceName = SERVICE,
      },
    ]);
    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = applying(stored, ORDER_CANCELLED),
    }.InitializeSchemaAsync();
    var underFormerName = await _queueWorkAsync(stored, perspective);
    var underRemovedHandler = await _queueWorkAsync(ORDER_CANCELLED, perspective);

    var services = new ServiceCollection();
    services.AddSingleton<IMessageTypeCatalog>(new RenamedCatalog(former));
    await using var provider = services.BuildServiceProvider();
    var renamed = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = applying(current),
      Services = provider,
    };
    await renamed.InitializeSchemaAsync();

    using (Assert.Multiple()) {
      await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
        (current, "perspective", perspective),
        (stored, "perspective", perspective),
      ]);
      await Assert.That(await _workExistsAsync(underFormerName)).IsTrue()
        .Because("the event was waiting to be applied; a rename must not drop it from the read model");
      await Assert.That(await _workExistsAsync(underRemovedHandler)).IsFalse()
        .Because("work for a handler that was really removed is still cleaned up");
      await Assert.That(await renamed.IsCurrentAsync()).IsTrue();
    }
  }

  /// <summary>
  /// #2837: a perspective is queued the events a converter turns into one it applies. Only the converter is added here, so
  /// the perspectives' own associations are unchanged and the hash has to cover it.
  /// </summary>
  [Test]
  public async Task Initializer_WhenAConverterIsAdded_AssociatesThePerspectiveWithWhatItReadsAsync() {
    const string perspective = "Sample.App.OrderPerspective";
    var applied = TypeNameFormatter.Format(typeof(OrderPlacedAfterTheRename));
    var registry = new FixedRunnerRegistry([
      new PerspectiveRegistrationInfo(perspective, "global::Sample.App.OrderPerspective", "global::Sample.App.OrderModel", [applied]) { ServiceName = SERVICE },
    ]);
    await new PostgresSchemaInitializer(ConnectionString, _orderEntries) { PerspectiveRunnerRegistry = registry }.InitializeSchemaAsync();
    await using var provider = new ServiceCollection().AddEventUpcaster<OrderConverter>().BuildServiceProvider();
    var converting = new PostgresSchemaInitializer(ConnectionString, _orderEntries) { PerspectiveRunnerRegistry = registry, Services = provider };

    await Assert.That(await converting.IsCurrentAsync()).IsFalse();
    await converting.InitializeSchemaAsync();

    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
      (applied, "perspective", perspective), (TypeNameFormatter.Format(typeof(OrderPlacedBeforeTheSplit)), "perspective", perspective),
    ]);
    await Assert.That(await converting.IsCurrentAsync()).IsTrue();
  }

  private sealed record OrderPlacedBeforeTheSplit : IEvent;

  private sealed class OrderConverter : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OrderPlacedBeforeTheSplit)];
    public IReadOnlyList<Type> TargetTypes => [typeof(OrderPlacedAfterTheRename)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderPlacedBeforeTheSplit;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  /// <summary>#3374: an event is queued for a perspective by the name it is stored under, which for a represented one is its sender's.</summary>
  [Test]
  public async Task Initializer_WhenAnAppliedEventRepresentsAnother_AssociatesThePerspectiveWithBothAsync() {
    const string perspective = "Sample.App.OrderPerspective";
    var local = TypeNameFormatter.Format(typeof(OrderPlacedElsewhere));
    var initializer = new PostgresSchemaInitializer(ConnectionString, _orderEntries) {
      PerspectiveRunnerRegistry = new FixedRunnerRegistry([
        new PerspectiveRegistrationInfo(perspective, "global::Sample.App.OrderPerspective", "global::Sample.App.OrderModel", [local]) { ServiceName = SERVICE },
      ]),
    };

    await initializer.InitializeSchemaAsync();

    await Assert.That(await _associationsForServiceAsync(SERVICE)).IsEquivalentTo([
      (local, "perspective", perspective), ("Elsewhere.Associations.OrderPlaced, Elsewhere.Contracts", "perspective", perspective),
    ]);
    await Assert.That(await initializer.IsCurrentAsync()).IsTrue();
  }

  [global::Whizbang.Core.Attributes.RepresentsMessage("Elsewhere.Associations.OrderPlaced, Elsewhere.Contracts")]
  public sealed record OrderPlacedElsewhere([property: StreamId] Guid OrderId) : IEvent;

  public sealed record OrderPlacedAfterTheRename([property: StreamId] Guid OrderId) : IEvent;

  private sealed class RenamedCatalog(string formerName) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new MessageTypeCatalogEntry(typeof(OrderPlacedAfterTheRename),
        TypeNameFormatter.GetFullName(TypeNameFormatter.Format(typeof(OrderPlacedAfterTheRename))), "event", null) {
        FormerNames = [formerName],
      },
    ];
  }

  private async Task<Guid> _queueWorkAsync(string eventType, string perspective) {
    var ids = new { stream = Guid.CreateVersion7(), evt = Guid.CreateVersion7(), work = Guid.CreateVersion7(), eventType, perspective };
    await _execAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at) "
      + "VALUES (@evt, @stream, @stream, 'TestAggregate', @eventType, 1, NOW())", ids);
    await _execAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at) "
      + "VALUES (@work, @stream, @perspective, @evt, 0, 0, NOW())", ids);
    return ids.work;
  }

  private async Task<bool> _workExistsAsync(Guid workId) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    return await conn.ExecuteScalarAsync<bool>(
      "SELECT EXISTS (SELECT 1 FROM wh_perspective_events WHERE event_work_id = @workId)", new { workId });
  }

  private async Task<List<(string MessageType, string AssociationType, string TargetName)>> _associationsForServiceAsync(string serviceName) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    var rows = await conn.QueryAsync<(string MessageType, string AssociationType, string TargetName)>(
      "SELECT message_type, association_type, target_name FROM wh_message_associations WHERE service_name = @serviceName",
      new { serviceName });
    return [.. rows];
  }

  private async Task<(string ContentHash, int Status)?> _ledgerRowAsync(string fileName) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    var row = await conn.QuerySingleOrDefaultAsync<(string ContentHash, int Status)>(
      "SELECT content_hash, status FROM wh_schema_migrations WHERE file_name = @fileName",
      new { fileName });
    return row == default ? null : row;
  }

  private async Task _execAsync(string sql, object? param = null) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.ExecuteAsync(sql, param);
  }

  private static ServiceProvider _serviceProvider(IReadOnlyList<string>? handled) {
    var services = new ServiceCollection();
    services.AddSingleton<IConsumerRegistry>(new FixedConsumerRegistry(handled));
    return services.BuildServiceProvider();
  }

  private sealed class FixedRunnerRegistry(IReadOnlyList<PerspectiveRegistrationInfo> perspectives) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => perspectives;
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
    public IReadOnlyList<Type> GetEventTypes() => [];
  }

  private sealed class FixedConsumerRegistry(IReadOnlyList<string>? handled) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => false;
    public IReadOnlyList<string>? GetHandledCollectiveEventTypes() => handled;
  }

  private sealed class FixedFanOutRegistry(IReadOnlyList<PerspectiveFanOutEntry> entries) : IPerspectiveFanOutRegistry {
    public IReadOnlyList<PerspectiveFanOutEntry> Entries => entries;
  }

  private sealed class TestServiceInstance(Guid instanceId, string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = instanceId;
    public string ServiceName { get; } = serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      ServiceName = ServiceName,
      InstanceId = InstanceId,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }
}
