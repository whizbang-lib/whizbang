// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3271: a request abandoned while it reads through a lens ends quietly. Its read's token is canceled, so the read ends
/// in a cancellation and no retry is announced for it, although Npgsql reports the interrupted read as a transient fault;
/// and the request's scope, disposed while the read is still going on, does not throw out of the disposal: what failed is
/// a warning. Both through the production registration.
/// </summary>
/// <docs>fundamentals/lenses/lens-query-factory#a-read-its-caller-abandoned</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreLensQueryFactory.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class AbandonedLensReadTests : EFCoreTestBase {
  [Test]
  public async Task AReadCanceledWhileItReads_IsAttemptedOnce_EndsCanceled_AndNoRetryIsAnnouncedAsync() {
    var log = new RecordedLog();
    await using var services = _service(log);
    await using var scope = services.CreateAsyncScope();
    var strategy = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>().Database.CreateExecutionStrategy();
    using var caller = new CancellationTokenSource();
    var attempts = 0;

    var failure = await Assert.That(async () => await strategy.ExecuteAsync(async _ => {
      attempts++;
      await caller.CancelAsync();
      throw _interruptedRead();
    }, caller.Token)).Throws<OperationCanceledException>();

    await Assert.That(failure!.CancellationToken).IsEqualTo(caller.Token);
    await Assert.That(attempts).IsEqualTo(1);
    await Assert.That(log.Entries.Where(e => e.Id == CoreEventId.ExecutionStrategyRetrying)).IsEmpty()
      .Because("the caller has left: a canceled read is not a transient failure, and a retry warning reads like a database fault");
  }

  /// <summary>The same interrupted read with nobody canceling it is what the strategy retries, as before.</summary>
  [Test]
  public async Task AReadInterruptedForACallerStillWaiting_IsRetriedAsync() {
    var log = new RecordedLog();
    await using var services = _service(log);
    await using var scope = services.CreateAsyncScope();
    var strategy = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>().Database.CreateExecutionStrategy();
    using var caller = new CancellationTokenSource();
    var attempts = 0;

    var result = await strategy.ExecuteAsync(_ => ++attempts == 1 ? throw _interruptedRead() : Task.FromResult(attempts), caller.Token);

    await Assert.That(result).IsEqualTo(2);
    await Assert.That(log.Entries.Count(e => e.Id == CoreEventId.ExecutionStrategyRetrying)).IsEqualTo(1);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ALensDisposedWhileItsReadIsStillGoingOn_DoesNotThrow_AndWarnsNamingWhatFailedAsync(bool asynchronously) {
    var log = new RecordedLog();
    var pending = new PendingRead();
    await using var services = _service(log, pending);
    var lens = services.GetRequiredService<ILensQuery<Order>>();
    var read = lens.Scope(QueryScope.Global).Query.ToListAsync();
    await pending.Reading;

    await _disposeAsync(lens, asynchronously);
    await _disposeAsync(lens, asynchronously);

    await _assertOneWarningAsync(log, "EFCoreLensQueryFactory", pending);
    await pending.EndAsync(read);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AMultiModelLensDisposedWhileItsReadIsStillGoingOn_DoesNotThrow_AndWarnsNamingWhatFailedAsync(bool asynchronously) {
    var log = new RecordedLog();
    var pending = new PendingRead();
    await using var services = _service(log, pending);
    var lens = services.GetRequiredService<ILensQuery<Order, SamplePerspectiveModel>>();
    var read = lens.Scope(QueryScope.Global).Query<Order>().ToListAsync();
    await pending.Reading;

    await _disposeAsync(lens, asynchronously);
    await _disposeAsync(lens, asynchronously);

    await _assertOneWarningAsync(log, "EFCorePostgresLensQuery", pending);
    await pending.EndAsync(read);
  }

  private static async Task _assertOneWarningAsync(RecordedLog log, string owner, PendingRead pending) {
    var warnings = log.Entries.Where(e => e.Level >= LogLevel.Warning && ReferenceEquals(e.Exception, pending.Failure)).ToList();
    await Assert.That(warnings).Count().IsEqualTo(1).Because("the disposal's failure is reported once, and not as an error: no data is affected");
    await Assert.That(warnings[0].Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warnings[0].Message).Contains(owner);
    await Assert.That(warnings[0].Message).Contains(nameof(WorkCoordinationDbContext));
  }

  private static async Task _disposeAsync(object lens, bool asynchronously) {
    if (asynchronously) {
      await ((IAsyncDisposable)lens).DisposeAsync();
    } else {
      ((IDisposable)lens).Dispose();
    }
  }

  /// <summary>A read cut short, as Npgsql reports it: transient, whoever cut it.</summary>
  private static NpgsqlException _interruptedRead() =>
    new("Exception while reading from stream", new IOException("Unable to read data from the transport connection: Operation canceled."));

  /// <summary>A service registered the production way; with a <paramref name="pending"/> read, its lenses' contexts hold it.</summary>
  private ServiceProvider _service(RecordedLog log, PendingRead? pending = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = ConnectionString }).Build());
    services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
    _ = services.AddWhizbang().WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    // Read outside a started host: no startup releases the read-model barrier.
    services.RemoveAll<Whizbang.Core.Workers.IReadModelsReadyGate>();
    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<WorkCoordinationDbContext, Order, SamplePerspectiveModel>(
      services, new Dictionary<Type, string> { [typeof(Order)] = "order", [typeof(SamplePerspectiveModel)] = "sample" });
    if (pending is not null) {
      var options = new DbContextOptionsBuilder<WorkCoordinationDbContext>(DbContextOptions).AddInterceptors(pending).Options;
      services.Replace(ServiceDescriptor.Singleton<IDbContextFactory<WorkCoordinationDbContext>>(new Contexts(options)));
    }
    return services.BuildServiceProvider();
  }

  private sealed class Contexts(DbContextOptions<WorkCoordinationDbContext> options) : IDbContextFactory<WorkCoordinationDbContext> {
    public WorkCoordinationDbContext CreateDbContext() => new(options);
  }

  /// <summary>
  /// Holds a context's read open until <see cref="EndAsync"/>, and meanwhile fails the release of its connection as Npgsql
  /// does when it finds the connection's reader still reading.
  /// </summary>
  private sealed class PendingRead : DbCommandInterceptor, IDbConnectionInterceptor {
    private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the read is going on.</summary>
    public Task Reading => _reading.Task;

    public NpgsqlException Failure { get; } = new("Exception while reading from stream",
      new NotSupportedException("This method may not be called when another read operation is pending."));

    /// <summary>Lets the read go on, and waits for it to end, however it ends on the connection it lost.</summary>
    public async Task EndAsync(Task read) {
      _end.TrySetResult();
      await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) {
      _reading.TrySetResult();
      await _end.Task;
      return result;
    }

    public InterceptionResult ConnectionDisposing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
      throw Failure;

    public ValueTask<InterceptionResult> ConnectionDisposingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
      throw Failure;
  }

  private sealed record Entry(LogLevel Level, EventId Id, string Message, Exception? Exception);

  /// <summary>Every entry the service logs.</summary>
  private sealed class RecordedLog : ILoggerProvider, ILogger {
    private readonly ConcurrentQueue<Entry> _entries = new();

    public IReadOnlyCollection<Entry> Entries => _entries;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      _entries.Enqueue(new Entry(logLevel, eventId, formatter(state, exception), exception));

    public void Dispose() {
      // Nothing held.
    }
  }
}
