// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Fingerprint;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>An ephemeral event type a framework package cataloged by hand, with no fingerprint, before its build did.</summary>
public sealed record FirstFingerprintProbeAccepted : IEvent {
  /// <summary>The answer's stream.</summary>
  [StreamId]
  public Guid StreamId { get; init; }
}

/// <summary>
/// #3248: Whizbang.Sagas's catalog was kept by hand and left every type's definition hashes empty, so the type-definition
/// reconciler skipped its types and no definition was ever stored for them. The generated catalog fills the hashes. A
/// deployment that upgrades, and a rolling deploy with old and new instances side by side, then see a type's first
/// definition appear where none was stored. Nothing may treat that as a change: no drift, no lineage, no warning, and no
/// restart of a history walk that already ran over the type.
/// </summary>
/// <docs>fundamentals/events/type-definition-fingerprint</docs>
/// <code-under-test>src/Whizbang.Core/Fingerprint/TypeDefinitionReconciler.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1550_AFirstTypeDefinitionDoesNotRestartAHistoryWalk.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class FirstFingerprintUpgradeTests : EFCoreTestBase {
  private const string RECONCILE_CLAIM = "type_definition_reconcile_last_run";
  private static readonly int[] _registeredInTurn = [1, 0, 1, 0];
  private static readonly int[] _noDrift = [0, 0, 0, 0];
  private static readonly string _bare = TypeNameFormatter.FormatClrTypeName(typeof(FirstFingerprintProbeAccepted));

  // ===== The reconciler =====

  /// <summary>
  /// The upgrade: the previous release cataloged the type without hashes, so nothing was stored for it; the new release's
  /// first definition registers as the type's first, with nothing to drift from.
  /// </summary>
  [Test]
  public async Task AnUpgrade_TheFirstFingerprintOfATypeStoredWithoutOne_RegistersWithNoDriftLineageOrWarningAsync() {
    await using var conn = await _openAsync();
    var logger = new CapturingLogger();

    var before = await _reconcileAsync(conn, _unhashed(), logger);
    await Assert.That(before.TypesRegistered).IsEqualTo(0).Because("the control: the hand catalog's empty hashes are skipped");
    await Assert.That(await _definitionsAsync(conn)).IsEqualTo(0L);

    var after = await _reconcileAsync(conn, _hashed("schema-1"), logger);

    await Assert.That(after.TypesRegistered).IsEqualTo(1).Because("the generated catalog fingerprints the type");
    await Assert.That(after.DriftDetected).IsEqualTo(0).Because("a first definition has nothing to drift from");
    await Assert.That(await _definitionsAsync(conn)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_definition_lineage")).IsEqualTo(0L)
      .Because("no lineage edge: nothing was superseded");
    await Assert.That(logger.Warnings).IsEmpty().Because("an upgrade that fills a hash raises no alarm");
  }

  /// <summary>
  /// A rolling deploy: old instances catalog the type without hashes and new ones with them, and they reconcile in turn.
  /// One definition is stored, by the new instances; the old ones never register an empty one, so nothing flips back and
  /// forth, and no pass reports drift.
  /// </summary>
  [Test]
  public async Task ARollingDeploy_OldAndNewInstancesReconcilingInTurn_StoreOneDefinition_AndNeverDriftAsync() {
    await using var conn = await _openAsync();
    var logger = new CapturingLogger();

    var passes = new List<TypeDefinitionReconcileSummary>();
    foreach (var catalog in new[] { _hashed("schema-1"), _unhashed(), _hashed("schema-1"), _unhashed() }) {
      passes.Add(await _reconcileAsync(conn, catalog, logger));
    }

    await Assert.That(passes.Select(p => p.TypesRegistered)).IsEquivalentTo(_registeredInTurn)
      .Because("the control: every pass ran, and only the new instances register the type");
    await Assert.That(passes.Select(p => p.DriftDetected)).IsEquivalentTo(_noDrift);
    await Assert.That(await _definitionsAsync(conn)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_definition_lineage")).IsEqualTo(0L);
    await Assert.That(logger.Warnings).IsEmpty();
  }

  // ===== The history walks =====

  /// <summary>
  /// A history walk that ran over the type before it had a definition started under none (watermark 0). The type's first
  /// definition is not a change to it, so the walk is not started again: it adopts the definition and stays complete.
  /// </summary>
  [Test]
  public async Task AWalkThatRanBeforeTheTypeWasFingerprinted_IsNotRestartedByItsFirstDefinitionAsync() {
    await using var conn = await _openAsync();
    await _appendAsync(conn);
    await _appendAsync(conn);
    var walked = await _step().ReclassifyAsync(_services(_unhashed()), CancellationToken.None);
    await Assert.That(walked.EventsReclassified).IsEqualTo(2L).Because("the control: the walk ran before any definition existed");
    var startedAt = await _textAsync(conn, "SELECT started_at::text FROM wh_type_history_walks WHERE operation = 'ephemeral'");

    await _reconcileAsync(conn, _hashed("schema-1"), new CapturingLogger());
    var definition = await _scalarAsync(conn, "SELECT max(definition_id) FROM wh_type_definitions");
    var again = await _step().ReclassifyAsync(_services(_hashed("schema-1")), CancellationToken.None);

    await Assert.That(again.Batches).IsEqualTo(0).Because("the type's first definition changes nothing the walk did");
    await Assert.That(await _textAsync(conn, "SELECT started_at::text FROM wh_type_history_walks WHERE operation = 'ephemeral'"))
      .IsEqualTo(startedAt).Because("the walk was not started again");
    await Assert.That(await _scalarAsync(conn,
        "SELECT count(*) FROM wh_type_history_walks WHERE operation = 'ephemeral' AND completed_at IS NOT NULL AND definition_watermark = @d",
        ("d", definition)))
      .IsEqualTo(1L).Because("the walk stays complete and records the definition, so a later one is measured against it");
  }

  /// <summary>A definition newer than the first is a real change, and still walks the type again.</summary>
  [Test]
  public async Task ANewerDefinitionThanTheFirst_StillRestartsTheWalkAsync() {
    await using var conn = await _openAsync();
    await _appendAsync(conn);
    await _step().ReclassifyAsync(_services(_unhashed()), CancellationToken.None);
    await _reconcileAsync(conn, _hashed("schema-1"), new CapturingLogger());
    await _step().ReclassifyAsync(_services(_hashed("schema-1")), CancellationToken.None);

    await _reconcileAsync(conn, _hashed("schema-2"), new CapturingLogger());
    var again = await _step().ReclassifyAsync(_services(_hashed("schema-2")), CancellationToken.None);

    await Assert.That(again.Batches).IsGreaterThan(0).Because("a changed definition walks the type's history again");
  }

  // ===== Helpers =====

  private static MessageTypeCatalogEntry _unhashed() =>
    new(typeof(FirstFingerprintProbeAccepted), _bare, "event", null) { Ephemeral = new EphemeralInfo(default, default) };

  private static MessageTypeCatalogEntry _hashed(string schemaSeed) =>
    _unhashed() with {
      SettingsHash = new string('a', 64),
      SchemaHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(schemaSeed))),
    };

  // One instance's reconcile pass. The claim that keeps siblings from repeating it within a window is cleared first, so
  // each pass stands for a different instance's boot.
  private async Task<TypeDefinitionReconcileSummary> _reconcileAsync(NpgsqlConnection conn, MessageTypeCatalogEntry entry, CapturingLogger logger) {
    await _executeAsync(conn, "DELETE FROM wh_settings WHERE setting_key = @k", ("k", RECONCILE_CLAIM));
    await using var dbContext = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      dbContext, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    return await new TypeDefinitionReconciler(new SingleCoordinatorScopeFactory(coordinator),
        Options.Create(new EphemeralOptions()), logger, new Catalog(entry))
      .ReconcileAsync();
  }

  private static EphemeralHistoryReclassifyStep _step() => new(NullLogger.Instance, 10, 10);

  private ServiceProvider _services(MessageTypeCatalogEntry entry) =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .AddSingleton(Options.Create(new EphemeralOptions { ReconcileHistoricalOnStartup = true }))
      .AddSingleton<IMessageTypeCatalog>(new Catalog(entry))
      .BuildServiceProvider();

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static Task<long> _definitionsAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT count(*) FROM wh_type_definitions WHERE event_type = normalize_event_type(@t)", ("t", _bare));

  // An event of the type stored through the event store's append path, and numbered by the commit-order stamper.
  private async Task _appendAsync(NpgsqlConnection conn) {
    var stream = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<FirstFingerprintProbeAccepted> {
      MessageId = MessageId.New(),
      Payload = new FirstFingerprintProbeAccepted { StreamId = stream },
      Hops = [new MessageHop { Type = HopType.Current, Timestamp = DateTimeOffset.UnixEpoch, ServiceInstance = ServiceInstanceInfo.Unknown }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    await using (var context = CreateDbContext()) {
      await new EFCoreEventStore<WorkCoordinationDbContext>(context).AppendAsync(stream, envelope);
    }
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private sealed class Catalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }

  private sealed class CapturingLogger : ILogger<TypeDefinitionReconciler> {
    public List<string> Warnings { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (logLevel >= LogLevel.Warning) {
        Warnings.Add(formatter(state, exception));
      }
    }
  }

  // The reconciler resolves the scoped coordinator from a scope per pass; this hands it the test's coordinator.
  private sealed class SingleCoordinatorScopeFactory(IWorkCoordinator coordinator) : IServiceScopeFactory, IServiceScope, IServiceProvider {
    public IServiceScope CreateScope() => this;
    public IServiceProvider ServiceProvider => this;
    public object? GetService(Type serviceType) => serviceType == typeof(IWorkCoordinator) ? coordinator : null;
    public void Dispose() { }
  }
}
