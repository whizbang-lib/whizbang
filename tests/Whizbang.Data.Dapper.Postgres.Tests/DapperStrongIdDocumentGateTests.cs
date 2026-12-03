// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper driver and the strong-id document gate (#2518). The Dapper store writes a strongly-typed id as its UUID
/// string whatever the gate says, and its heartbeat says so from the first beat, so a schema with Entity Framework and
/// Dapper instances reaches the stored-form rewrite rather than holding it for the Dapper ones. The driver also asks
/// the gate at host start and each maintenance cycle, as the Entity Framework driver does, which latches the gate,
/// opens the process's form for any Entity Framework writer it hosts, and reports instances that cannot read it.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/StrongIdDocumentGateStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperSchemaInitializationRunner.cs</code-under-test>
[Category("Integration")]
public class DapperStrongIdDocumentGateTests {
  private const string WRITES = """{"stored_form_level":2,"strong_id_document_level":1,"strong_id_document_form":"uuid-string"}""";
  private const string EARLIER = """{"stored_form_level":2}""";

  private PerTestDatabase _database;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _database = await PerTestDatabaseFactory.CreateAsync("dapper_sid_gate");
  }

  [After(Test)]
  public async Task TeardownAsync() => await PerTestDatabaseFactory.DropAsync(_database.Name);

  private ServiceProvider _provider(JsonSerializerOptions? jsonOptions = null, ILoggerProvider? loggerProvider = null) {
    var services = new ServiceCollection();
    services.AddLogging(logging => {
      if (loggerProvider is not null) {
        logging.SetMinimumLevel(LogLevel.Debug).AddProvider(loggerProvider);
      }
    });
    services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    services.AddWhizbangPostgres(
      _database.ConnectionString, jsonOptions ?? JsonContextRegistry.CreateCombinedOptions(), initializeSchema: true,
      perspectiveEntries: [], managedObjects: null);
    return services.BuildServiceProvider();
  }

  private static async Task _startAsync(ServiceProvider provider) =>
    await provider.GetServices<IHostedService>().OfType<WhizbangDatabaseInitializerService>().Single()
      .StartAsync(CancellationToken.None);

  private async Task<string?> _rewriteHoldAsync() {
    await using var connection = new NpgsqlConnection(_database.ConnectionString);
    await connection.OpenAsync();
    return await StrongIdDocumentGate.RewriteHoldAsync(connection, "public");
  }

  /// <summary>Host start asks the gate, so the process knows the schema from its first write.</summary>
  [Test]
  public async Task HostStart_AsksTheGate_SoTheProcessKnowsTheSchemaAsync() {
    await using var provider = _provider();

    await _startAsync(provider);

    var known = StrongIdDocumentForms.IsOpen(_database.Name, "public") || StrongIdDocumentForms.IsHeld(_database.Name, "public");
    await Assert.That(known).IsTrue();
  }

  private async Task<string?> _metadataAsync(Guid instance) {
    await using var connection = new NpgsqlConnection(_database.ConnectionString);
    return await connection.ExecuteScalarAsync<string?>(
      "SELECT metadata::text FROM wh_service_instances WHERE instance_id = @instance", new { instance });
  }

  /// <summary>
  /// The Dapper store writes a strongly-typed id as its UUID string whatever the gate says, so its heartbeat says so from
  /// its first beat, before anything has asked the gate, with no form forced.
  /// </summary>
  [Test]
  public async Task TheDapperHeartbeat_SaysItWritesTheUuidString_FromItsFirstBeatAsync() {
    await using var provider = _provider();
    var self = provider.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    using var scope = provider.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    await _startAsync(provider);
    StrongIdDocumentForms.Hold(_database.Name, "public");

    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(self, "dapper-svc", "dapper-host", 2));

    await Assert.That(await _metadataAsync(self)).Contains("\"strong_id_document_form\": \"uuid-string\"")
      .Because("the Dapper store writes the UUID string even while this process holds the schema for its EF writers");
  }

  /// <summary>
  /// A Dapper store built with an application's own serializer options, without Whizbang's id converters, writes a
  /// strongly-typed id as the object <c>{"Value": ...}</c>, so its heartbeat does not say it writes the UUID string, and the
  /// stored-form rewrite waits for it (#2518).
  /// </summary>
  [Test]
  public async Task TheDapperHeartbeat_WithAnApplicationsOwnOptions_SaysWhatThoseOptionsWriteAsync() {
    var applications = new JsonSerializerOptions(JsonContextRegistry.CreateCombinedOptions());
    applications.Converters.Clear();
    applications.TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
    await Assert.That(JsonSerializer.Serialize(DapperProbeId.New(), applications)).StartsWith("{");
    await using var provider = _provider(applications);
    var self = provider.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    using var scope = provider.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    await _startAsync(provider);

    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(self, "dapper-svc", "dapper-host", 2));

    await Assert.That(await _metadataAsync(self)).DoesNotContain("strong_id_document_form")
      .Because("these options write the object form, so the heartbeat must not let the rewrite start");
  }

  /// <summary>
  /// A schema with an Entity Framework instance and a Dapper instance reaches the rewrite, driven through the real Dapper
  /// coordinator and the real maintenance step: the Dapper heartbeat says it writes the UUID string, and the step's
  /// check, which every instance in the fleet reads, opens the gate.
  /// </summary>
  [Test]
  public async Task AMixedFleet_ReachesTheRewrite_ThroughTheDapperCoordinatorAndStepAsync() {
    await using var provider = _provider();
    await _startAsync(provider);
    var self = provider.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    await using (var db = new NpgsqlConnection(_database.ConnectionString)) {
      await db.ExecuteAsync("SELECT record_heartbeat(@i, 'ef-svc', 'ef-host', 1, @m::jsonb, NULL, '0.4522.0')",
        new { i = Guid.CreateVersion7(), m = WRITES });
    }
    using var scope = provider.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<StrongIdDocumentGateStep>().Single();

    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(self, "dapper-svc", "dapper-host", 2));
    var answer = await step.CheckAsync(scope.ServiceProvider, CancellationToken.None);
    var hold = await _rewriteHoldAsync();

    await Assert.That(answer.State).IsEqualTo(StrongIdDocumentGateState.Open).Because("the check that latches the gate answers open");
    await Assert.That(StrongIdDocumentForms.IsOpen(_database.Name, "public")).IsTrue()
      .Because("the step opened the process's write form for this schema");
    await Assert.That(hold).IsNull().Because("every live instance, the Dapper one included, writes the UUID string");
  }

  /// <summary>
  /// This host's heartbeat, which says it reads and writes the UUID string, and one of an Entity Framework instance that
  /// does too, so every live instance reads it and the next check latches the gate.
  /// </summary>
  private async Task _beatAsync(ServiceProvider provider, IServiceScope scope) {
    var self = provider.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
      .RecordHeartbeatAsync(new HeartbeatRequest(self, "dapper-svc", "dapper-host", 2));
    await using var db = new NpgsqlConnection(_database.ConnectionString);
    await db.ExecuteAsync("SELECT record_heartbeat(@i, 'ef-svc', 'ef-host', 1, @m::jsonb, NULL, '0.4522.0')",
      new { i = Guid.CreateVersion7(), m = WRITES });
  }

  /// <summary>
  /// The maintenance cycle runs the step, which asks the gate: with every live instance reading the UUID string, the
  /// cycle latches it and opens the process's write form, and the step logs the answer to the host's logger.
  /// </summary>
  [Test]
  public async Task TheStep_RunByTheMaintenanceCycle_AsksTheGate_AndLogsTheAnswerToTheHostsLoggerAsync() {
    var recorded = new RecordingLoggerProvider();
    await using var provider = _provider(loggerProvider: recorded);
    await _startAsync(provider);
    using var scope = provider.CreateScope();
    await _beatAsync(provider, scope);
    var step = StrongIdDocumentGateStep.FromServices(scope.ServiceProvider);

    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(StrongIdDocumentForms.IsOpen(_database.Name, "public")).IsTrue()
      .Because("the cycle's check latched the gate and opened the process's write form for this schema");
    await Assert.That(recorded.Messages).Contains(m => m.StartsWith("Strong-id document gate in public: ", StringComparison.Ordinal));
  }

  /// <summary>A host without logging still gets a working step: it asks the gate and logs nowhere.</summary>
  [Test]
  public async Task TheStep_FromAHostWithoutLogging_StillAsksTheGateAsync() {
    await using var provider = _provider();
    await _startAsync(provider);
    using var scope = provider.CreateScope();
    await _beatAsync(provider, scope);
    await using var withoutLogging = new ServiceCollection().BuildServiceProvider();
    var step = StrongIdDocumentGateStep.FromServices(withoutLogging);

    var answer = await step.CheckAsync(scope.ServiceProvider, CancellationToken.None);

    await Assert.That(answer.State).IsEqualTo(StrongIdDocumentGateState.Open);
    await Assert.That(StrongIdDocumentForms.IsOpen(_database.Name, "public")).IsTrue();
  }

  /// <summary>
  /// A gate that cannot be asked at host start is never fatal: the start completes, the schema is held under the name the
  /// server gives the database unless the process already knows it, and the failure is logged as a Warning carrying what
  /// failed. Here the check fails while reporting a live instance that cannot read the UUID string, through the host's
  /// logger.
  /// </summary>
  [Test]
  public async Task HostStart_WhenTheGateCannotBeAsked_StartsAnyway_AndLogsWhyAsync() {
    await using (var first = _provider()) {
      await _startAsync(first);
      using var scope = first.CreateScope();
      await _beatAsync(first, scope);
    }
    await using (var db = new NpgsqlConnection(_database.ConnectionString)) {
      await db.OpenAsync();
      await Assert.That((await StrongIdDocumentGate.CheckAsync(db, "public")).State).IsEqualTo(StrongIdDocumentGateState.Open);
      await db.ExecuteAsync("SELECT record_heartbeat(@i, 'old-svc', 'old-host', 1, @m::jsonb, NULL, '0.4521.0')",
        new { i = Guid.CreateVersion7(), m = EARLIER });
    }
    var recorded = new RecordingLoggerProvider(throwOn: "fail on every converted row");
    await using var second = _provider(loggerProvider: recorded);

    await _startAsync(second);

    await Assert.That(recorded.Messages).Contains(m => m.StartsWith("Could not ask the strong-id document gate", StringComparison.Ordinal));
    await Assert.That(recorded.Exceptions).Contains(e => e.ToString().Contains(RecordingLoggerProvider.FAILURE, StringComparison.Ordinal))
      .Because("the Warning carries the exception that stopped the check");
    await Assert.That(StrongIdDocumentForms.IsOpen(_database.Name, "public")).IsTrue()
      .Because("the check opened the schema before it failed, and holding a schema never closes one already open");
  }
}

/// <summary>
/// Records every message and exception logged through it, and throws when a message contains the given marker: a
/// stand-in for a check that fails part way.
/// </summary>
internal sealed class RecordingLoggerProvider(string? throwOn = null) : ILoggerProvider {
  public const string FAILURE = "the logger failed while the gate was being asked";

  private readonly Lock _gate = new();
  private readonly List<string> _messages = [];
  private readonly List<Exception> _exceptions = [];

  public IReadOnlyList<string> Messages {
    get {
      lock (_gate) {
        return [.. _messages];
      }
    }
  }

  public IReadOnlyList<Exception> Exceptions {
    get {
      lock (_gate) {
        return [.. _exceptions];
      }
    }
  }

  public ILogger CreateLogger(string categoryName) => new Recorder(this);

  public void Dispose() { }

  private void _record(string message, Exception? exception) {
    lock (_gate) {
      _messages.Add(message);
      if (exception is not null) {
        _exceptions.Add(exception);
      }
    }
    if (throwOn is not null && message.Contains(throwOn, StringComparison.Ordinal)) {
      throw new InvalidOperationException(FAILURE);
    }
  }

  private sealed class Recorder(RecordingLoggerProvider owner) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      owner._record(formatter(state, exception), exception);
  }
}

/// <summary>A strongly-typed id registered in this test assembly, so the Dapper heartbeat has one to ask about (#2518).</summary>
[Whizbang.Core.WhizbangId]
public readonly partial struct DapperProbeId;
