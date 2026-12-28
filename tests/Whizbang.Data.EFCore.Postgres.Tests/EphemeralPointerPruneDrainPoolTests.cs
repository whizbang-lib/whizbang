// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3354: the pointer prune's drain in a service with two pooled connections. A call takes one of them and never both, and
/// between two calls the drain holds neither, so the service's messages are stored while a backlog drains (#3349 is a read
/// that held them).
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#a-drain-is-many-short-calls</docs>
/// <code-under-test>src/Whizbang.Core/Workers/EphemeralPointerPruneDrain.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class EphemeralPointerPruneDrainPoolTests : EFCoreTestBase {
  private const int BACKLOG = 5;
  // A backstop for a signal that never comes, never a wait a passing test spends.
  private static readonly TimeSpan _backstop = TimeSpan.FromSeconds(60);

  [Test]
  public async Task WithAPoolOfTwoConnections_AMessageIsStored_WhileALaterCallOfTheDrainIsRunningAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _backlogAsync(conn);
    await using var blocker = await _openAsync(cancellationToken);
    await using var service = new Service(ConnectionString);
    NpgsqlTransaction? blocking = null;
    // Before the drain's second call is admitted, a lock that keeps it in flight: it reads the snapshots, no inbox store does.
    var admission = new Watched(service.Admission, async () => {
      if (blocking is null) {
        blocking = await blocker.BeginTransactionAsync(cancellationToken);
        await _executeAsync(blocker, "LOCK TABLE wh_perspective_snapshots IN ACCESS EXCLUSIVE MODE");
        service.Calls.Expect();
      }
    });
    var messageId = Guid.CreateVersion7();

    var drain = service.DrainAsync(admission, cancellationToken);
    await Task.WhenAny(service.Calls.Reached, drain).WaitAsync(_backstop, cancellationToken);
    var running = !drain.IsCompleted;
    // A store that fails is asserted only after the drain is let go: a test that threw here would wait on it to clean up.
    string? failure = null;
    try {
      await using var scope = service.Root.CreateAsyncScope();
      await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
        .StoreInboxMessagesAsync([_inbox(messageId)], partitionCount: 100, cancellationToken);
    } catch (NpgsqlException ex) {
      failure = ex.Message;
    }
    if (blocking is not null) {
      await blocking.CommitAsync(cancellationToken);
      await blocking.DisposeAsync();
    }
    var pruned = await drain.WaitAsync(_backstop, cancellationToken);

    await Assert.That(running).IsTrue().Because("the drain's second call was in flight while the message was stored");
    await Assert.That(failure).IsNull().Because("the drain leaves the service a connection to store with");
    await Assert.That(pruned).IsEqualTo((long)BACKLOG);
    await Assert.That(await _countAsync(conn, $"SELECT count(*) FROM wh_inbox WHERE message_id = '{messageId}'")).IsEqualTo(1L);
  }

  [Test]
  public async Task BetweenTwoCalls_TheDrainHoldsNoConnection_NoTransaction_AndNoLockAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _backlogAsync(conn);
    await using var service = new Service(ConnectionString);
    var free = 0;
    var admission = new Watched(service.Admission, async () => {
      // Both of the pool's connections can be taken, and the claim the last call held is gone.
      await using var first = await service.DataSource.OpenConnectionAsync(cancellationToken);
      await using var second = await service.DataSource.OpenConnectionAsync(cancellationToken);
      await _executeAsync(second, "SELECT 1 FROM wh_settings WHERE setting_key = 'ephemeral_pointer_prune_last_run' FOR UPDATE NOWAIT");
      free++;
    });

    var pruned = await service.DrainAsync(admission, cancellationToken);

    await Assert.That(free).IsEqualTo(BACKLOG - 1).Because("the drain made a call a pointer, and nothing was held before any later one");
    await Assert.That(pruned).IsEqualTo((long)BACKLOG);
  }

  // ---------------------------------------------------------------------------------------------

  // A pointer a call, each the whole of a framework stream, and an event above them all.
  private static Task _backlogAsync(NpgsqlConnection conn) => _executeAsync(conn, $"""
    INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence, flags)
    SELECT gen_random_uuid(), s.id, s.id, 'Bulk', 'Whizbang.Core.Events.System.PerspectiveRebuildCompleted, Whizbang.Core', 1,
           NOW() - INTERVAL '200 days', nextval('wh_commit_seq'), 8
    FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, {BACKLOG})) s;
    INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence, flags)
    SELECT gen_random_uuid(), s.id, s.id, 'Bulk', 'Contracts.Later', 1, NOW() - INTERVAL '1 day', nextval('wh_commit_seq'), 0
    FROM (SELECT gen_random_uuid() AS id) s;
    UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'ephemeral_deep_maintenance_enabled';
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('ephemeral_pointer_prune_batch_size', '1', 'integer', 't')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
    """);

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    return conn;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static InboxMessage _inbox(Guid messageId) => new() {
    MessageId = messageId,
    HandlerName = "PruneDrainHandler",
    Envelope = CreateTestEnvelope(messageId),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement]], Whizbang.Core",
    MessageType = "Contracts.PruneDrainMessage, Contracts",
    StreamId = Guid.CreateVersion7(),
    IsEvent = false,
    Metadata = new EnvelopeMetadata { MessageId = Whizbang.Core.ValueObjects.MessageId.From(messageId), Hops = [] },
  };

  /// <summary>A service with its own pool of two connections, which the drain, its admission and the message path share.</summary>
  private sealed class Service : IAsyncDisposable {
    public Service(string connectionString) {
      var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString) {
        MaxPoolSize = 2,
        Timeout = 5,   // how long a store that finds the pool taken waits before it fails: only a failing test spends it
        ApplicationName = "prune-drain-" + Guid.NewGuid().ToString("N")[..12],
      }.ConnectionString);
      builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
      builder.UseVector();
      builder.UseLoggerFactory(LoggerFactory.Create(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(Calls)));
      DataSource = builder.Build();
      var contexts = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
        .UseNpgsql(DataSource, npgsql => npgsql.UseWhizbangFunctions())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      var services = new ServiceCollection();
      services.AddScoped(_ => new WorkCoordinationDbContext(contexts));
      services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()));
      Root = services.BuildServiceProvider();
      Admission = new PostgresHeavyWorkAdmission(DataSource.OpenConnectionAsync,
        Options.Create(new HeavyWorkOptions { MaxConcurrent = 100, MaxBackendShare = 1 })) {
        Prefix = "prune-drain-heavy-" + Guid.NewGuid().ToString("N")[..12] + "-",
      };
    }

    public ServiceProvider Root { get; }
    public NpgsqlDataSource DataSource { get; }
    public IHeavyWorkAdmission Admission { get; }
    public CallSignal Calls { get; } = new();

    /// <summary>One cycle's share, as the maintenance worker runs it, on one scope. Returns what it removed.</summary>
    public async Task<long> DrainAsync(IHeavyWorkAdmission admission, CancellationToken cancellationToken) {
      await using var scope = Root.CreateAsyncScope();
      var pruned = 0L;
      _ = await EphemeralPointerPruneDrain.RunAsync(scope.ServiceProvider.GetRequiredService<IWorkCoordinator>(), admission,
        TimeSpan.FromDays(1), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), rows => pruned += rows, cancellationToken);
      return pruned;
    }

    public async ValueTask DisposeAsync() {
      await Root.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  /// <summary>The admission, with a look at the service each time the drain asks for its next call.</summary>
  private sealed class Watched(IHeavyWorkAdmission admission, Func<Task> before) : IHeavyWorkAdmission {
    public async Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      await before();
      return await admission.TryAdmitAsync(kind, cancellationToken);
    }
  }

  /// <summary>Completes when the data source sends a prune once one is expected: Npgsql logs a command as it starts.</summary>
  private sealed class CallSignal : ILoggerProvider, ILogger {
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _expected;
    public Task Reached => _reached.Task;
    public void Expect() => Volatile.Write(ref _expected, 1);
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (Volatile.Read(ref _expected) > 0 && formatter(state, exception).Contains("prune_ancient_ephemeral_pointers", StringComparison.Ordinal)) {
        _reached.TrySetResult();
      }
    }
    public void Dispose() => _reached.TrySetCanceled();
  }
}
