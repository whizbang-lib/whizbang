// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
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
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A service started the way a consumer starts it, with an application role that has data rights only and the
/// owner as the <c>-init</c> connection. Startup migrates, every startup and maintenance step runs, a published event
/// is applied to its perspective, and nothing on the way needs schema rights from the application role. The control start, with no <c>-init</c> connection,
/// fails: that is what shows the role is really restricted.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/SchemaInitConnection.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class DataOnlyRoleE2ETests {
  private const string PASSWORD = "data-only";
  private const string ANOTHER_TESTS_FAILURE = "abandoned by another test";

  private PerTestDatabase _database;
  private string _server = null!;
  private string _role = null!;
  private string _applicationConnection = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    // The cleanup-horizon server: a test here manufactures bloat, which waits for deleted rows to become removable,
    // and on the shared container any other test's transaction holds that back (#3257).
    _server = await CleanupHorizonServer.ConnectionStringAsync(CancellationToken.None);
    _database = await PerTestDatabaseFactory.CreateOnServerAsync(_server, "dataonly");
    _role = $"wh_app_{Guid.NewGuid():N}"[..30];
    var owner = new NpgsqlConnectionStringBuilder(_database.ConnectionString).Username;
    // Rights on what the owner creates later, granted up front: the role never gets them any other way.
    await _execAsync($"""
      CREATE ROLE {_role} LOGIN PASSWORD '{PASSWORD}';
      REVOKE CREATE ON SCHEMA public FROM PUBLIC;
      GRANT USAGE ON SCHEMA public TO {_role};
      ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {_role};
      ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA public GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO {_role};
      ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA public GRANT EXECUTE ON FUNCTIONS TO {_role};
      """);
    _applicationConnection = new NpgsqlConnectionStringBuilder(_database.ConnectionString) {
      Username = _role,
      Password = PASSWORD,
    }.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropFromServerAsync(_server, _database.Name);
    await using var admin = new NpgsqlConnection(_server);
    await admin.OpenAsync();
    await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS {_role}", admin);
    await drop.ExecuteNonQueryAsync();
  }

  private async Task _execAsync(string sql) {
    await using var db = new NpgsqlConnection(_database.ConnectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private IHost _buildHost(bool withInitConnection, ErrorLog errors) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has: the
    // development container validation would trip over runners this test assembly generates for its other contexts.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    var connectionStrings = new Dictionary<string, string?> { ["ConnectionStrings:db"] = _applicationConnection };
    if (withInitConnection) {
      connectionStrings["ConnectionStrings:db-init"] = _database.ConnectionString;
    }
    builder.Configuration.AddInMemoryCollection(connectionStrings);
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(errors);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    builder.Services.AddSingleton<Whizbang.Core.RunControl.IProcessExitCode>(_exitCodes);
    builder.Services.Configure<MaintenanceWorkerOptions>(o => o.AllowTableRewrite = true);
    builder.Services.AddSingleton<ITransport>(new InProcessTransport());
    _ = builder.Services.AddWhizbang().WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    // The published event carries no caller: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    return builder.Build();
  }

  // #2508: each phase waits on its own signal for as long as it takes; one deadline for the whole test names a hang.
  private readonly StartupPhases _phases = new(TimeProvider.System); // review-checks:allow: a hang detector for the whole test; every phase waits on its own signal, and nothing passes or fails on elapsed time unless the test hangs

  /// <summary>Runs one phase, so a hang names where it happened instead of running into the test's timeout.</summary>
  private Task _phaseAsync(string phase, Func<Task> work, IHost? host = null, ErrorLog? errors = null) =>
    _phases.RunAsync(phase, work, () => _describe(host, errors));

  private static string _describe(IHost? host, ErrorLog? errors) {
    var steps = host?.Services.GetService<IStartupPipelineState>()?.SnapshotSteps()
      .Select(s => $"{s.Name}={s.Status}/{s.Outcome}: {s.Reason}") ?? [];
    // #2419: the Migrate step spans the startup stages Preflight to Coordinate; the stage and its message say which
    // of them a hang is in, which the step alone does not.
    var stage = host?.Services.GetService<IStartupStageReporter>()?.Current is { } current
      ? $"{current.Stage}: {current.Message}"
      : "none reported";
    return $"Startup stage: [{stage}]. "
      + $"Startup steps: [{string.Join("; ", steps)}]. "
      + $"Errors logged: [{string.Join(" | ", errors?.Entries ?? [])}]. "
      + $"Unobserved tasks reported, of any test: [{string.Join(" | ", errors?.UnobservedTasks ?? [])}]";
  }

  private static async Task<IReadOnlyList<StartupStepResult>> _startAsync(IHost host, CancellationToken cancellationToken) {
    await host.StartAsync(cancellationToken);
    await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
    var state = host.Services.GetRequiredService<IStartupPipelineState>();
    await state.WaitForAsync(FrameworkStartupSteps.REWRITE, cancellationToken);
    return state.Completed;
  }

  [Test]
  [Timeout(300000)]
  public async Task UnderADataOnlyRole_WithTheOwnerAsInit_TheServiceStartsAndMaintainsItselfAsync(CancellationToken cancellationToken) {
    var errors = new ErrorLog();

    // First start: migrations run on the init connection and create everything the role is then granted.
    using (var first = _buildHost(withInitConnection: true, errors)) {
      IReadOnlyList<StartupStepResult> steps = [];
      await _phaseAsync("first start", async () => steps = await _startAsync(first, cancellationToken), first, errors);
      await Assert.That(steps.Where(s => s.Outcome == StartupStepOutcome.Failed).Select(s => $"{s.Name}: {s.Reason}")).IsEmpty();
      // #3149: a task another test of this process abandoned, reported while this service runs, is not this service's
      // error. Raised here on purpose, so the test holds that on every run instead of when a collection happens to land.
      UnobservedTaskReports.Raise(ANOTHER_TESTS_FAILURE);
      await Assert.That(errors.UnobservedTasks).Contains(e => e.Contains(ANOTHER_TESTS_FAILURE, StringComparison.Ordinal))
        .Because("positive control: the running host was told of the other test's task");
      await Assert.That(errors.Entries).IsEmpty()
        .Because("nothing a starting service does may need schema rights from its application role");
      await _phaseAsync("first stop", () => first.StopAsync(cancellationToken), first, errors);
      await _phaseAsync("first dispose", () => Task.Run(first.Dispose), errors: errors);
    }
    // #1333: stopping and disposing a host logs nothing either; the batchers' last flush ran against a disposed
    // service provider until they were flushed while the host stops.
    await Assert.That(errors.Entries).IsEmpty()
      .Because("a host stops and disposes without a flush running against a disposed service provider");

    // A rewrite owed between starts, as a migration or the bloat detector records one.
    await TableBloat.ManufactureAsync(_database.ConnectionString, cancellationToken);
    await _execAsync("SELECT wh_request_table_rewrite('wh_settings')");
    // #3363: autovacuum may reach a table's VACUUM before its first ANALYZE, which leaves it a row count and no column
    // statistics. Made here on purpose, on the one other table of a fresh service with enough rows to be measured, so the
    // test holds on every run that such a table is not rewritten, instead of when autovacuum happens to land.
    await _execAsync("ALTER TABLE wh_partition_ownership SET (autovacuum_enabled = false)");
    await _execAsync("UPDATE wh_partition_ownership SET partition_number = partition_number");
    await _execAsync("VACUUM wh_partition_ownership");

    // Second start: the rewrite step and every maintenance step run with the application role as the main connection.
    var restartErrors = new ErrorLog();
    using var second = _buildHost(withInitConnection: true, restartErrors);
    IReadOnlyList<StartupStepResult> restart = [];
    await _phaseAsync("second start", async () => restart = await _startAsync(second, cancellationToken), second, restartErrors);
    await Assert.That(restart.Where(s => s.Outcome == StartupStepOutcome.Failed).Select(s => $"{s.Name}: {s.Reason}")).IsEmpty();
    var rewrite = restart.Single(s => s.Name == FrameworkStartupSteps.REWRITE);
    await Assert.That(rewrite.Reason).Contains("rewrote 1 table")
      .Because($"the owed rewrite ran through the init connection; the step reported {rewrite.Outcome}: {rewrite.Reason}");

    await _phaseAsync("maintenance steps", async () => {
      await using var scope = second.Services.CreateAsyncScope();
      foreach (var step in scope.ServiceProvider.GetServices<IMaintenanceStep>()) {
        await step.RunAsync(scope.ServiceProvider, cancellationToken);
      }
    });
    // A message through the running service: published, stored, claimed and applied to a perspective row.
    var perspectives = second.Services.GetHostedWorkers().OfType<PerspectiveWorker>().Single();
    var streamId = (Guid)TrackedGuid.New();
    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    perspectives.OnPerspectiveEventProcessed += e => {
      if (e.StreamId == streamId) {
        applied.TrySetResult();
      }
    };
    await _phaseAsync("publish and apply", async () => {
      await second.Services.GetRequiredService<IDispatcher>()
        .PublishAsync(new SampleOrderCreatedEvent { OrderId = new TestOrderId(streamId), Amount = 42m });
      await applied.Task.WaitAsync(cancellationToken);
    }, second, restartErrors);
    await using (var db = new NpgsqlConnection(_database.ConnectionString)) {
      await db.OpenAsync(cancellationToken);
      await using var row = new NpgsqlCommand("SELECT count(*) FROM wh_per_order WHERE id = @id", db);
      row.Parameters.AddWithValue("id", streamId);
      await Assert.That((long)(await row.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(1L)
        .Because("the application role wrote the perspective row");
    }

    await Assert.That(restartErrors.Entries).IsEmpty()
      .Because("nothing a running service does may need schema rights from its application role");

    await _phaseAsync("second stop", () => second.StopAsync(cancellationToken), second, restartErrors);
    await _phaseAsync("second dispose", () => Task.Run(second.Dispose), errors: restartErrors);
    await Assert.That(restartErrors.Entries).IsEmpty()
      .Because("a host stops and disposes without a flush running against a disposed service provider");
  }

  [Test]
  [Timeout(180000)]
  public async Task UnderADataOnlyRole_WithNoInitConnection_StartupCannotMigrateAsync(CancellationToken cancellationToken) {
    using var host = _buildHost(withInitConnection: false, new ErrorLog());

    // #1636: the bootstrap, Preflight's first schema work, is what meets the refusal, and fails the start naming it.
    // #2126: the failure is an exit, a startup failure (exit code 4), not an exception out of host start.
    await host.StartAsync(cancellationToken);
    await host.WaitForShutdownAsync(cancellationToken);
    var exit = host.Services.GetRequiredService<Whizbang.Core.RunControl.IWhizbangInstanceExit>();

    await Assert.That(exit.Cause).IsEqualTo(Whizbang.Core.RunControl.ExitCause.StartupFailure)
      .Because("the role cannot create the schema: without this, the test above would prove nothing about the role");
    await Assert.That(exit.Report!.Record.ExceptionType).IsEqualTo(typeof(SchemaBootstrapException).FullName)
      .Because("the bootstrap's refusal, carrying the server's, is what the exit names");
    await Assert.That(_exitCodes.Codes).IsEquivalentTo([4]);
  }

  private readonly RecordingExitCodes _exitCodes = new();

  /// <summary>The test process keeps its own exit code; the host's are recorded instead.</summary>
  private sealed class RecordingExitCodes : Whizbang.Core.RunControl.IProcessExitCode {
    public List<int> Codes { get; } = [];
    public void SetExitCode(int exitCode) => Codes.Add(exitCode);
  }

  /// <summary>
  /// Every log entry at Error or above, kept so a failure the service only logs still fails the test. The reports of
  /// unobserved tasks are kept apart: they name any test's task, not this service's (<see cref="UnobservedTaskReports"/>).
  /// </summary>
  private sealed class ErrorLog : ILoggerProvider {
    public ConcurrentQueue<string> Entries { get; } = new();

    /// <summary>The unobserved tasks the host was told of, whichever test of the process abandoned them.</summary>
    public ConcurrentQueue<string> UnobservedTasks { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);
    public void Dispose() { }

    private sealed class Logger(string category, ErrorLog log) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        if (IsEnabled(logLevel)) {
          // The whole exception, stack and inner exceptions included, so the entry says which operation failed.
          (UnobservedTaskReports.Is(category, eventId) ? log.UnobservedTasks : log.Entries).Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
      }
    }
  }
}
