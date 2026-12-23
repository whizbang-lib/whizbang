// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Every lens that owns the context it reads through releases it the same way (#3271): once, with a failure reported to
/// its logger factory as a warning, or thrown when it has none, so a failure is never silent.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/OwnedLensContext.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresLensQuery.cs</code-under-test>
[Category("Unit")]
[Category("Shard5")]
public class OwnedLensContextTests {
  private static readonly Dictionary<Type, string> _tables = [];

  public static IEnumerable<Func<(string Owner, Func<DbContext, ILoggerFactory?, object> Create, Func<object, ILoggerFactory?> LoggerFactoryOf)>> Owners() {
    yield return () => ("EFCoreLensQueryFactory", static (c, l) => new EFCoreLensQueryFactory<DbContext>(new Contexts(c), _tables) { LoggerFactory = l }, static o => ((EFCoreLensQueryFactory<DbContext>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A, B>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A, B>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A, B, A>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A, B, A>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A, B, A, B>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A, B, A, B>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A, B, A, B, A>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A, B, A, B, A>)o).LoggerFactory);
    yield return () => ("EFCorePostgresLensQuery", static (c, l) => new EFCorePostgresLensQuery<A, B, A, B, A, B, A, B, A, B>(c, _tables) { LoggerFactory = l }, static o => ((EFCorePostgresLensQuery<A, B, A, B, A, B, A, B, A, B>)o).LoggerFactory);
  }

  [Test]
  [MethodDataSource(nameof(Owners))]
  public async Task AFailedRelease_IsOneWarningNamingTheOwnerAndTheContextAsync(
      string owner, Func<DbContext, ILoggerFactory?, object> create, Func<object, ILoggerFactory?> loggerFactoryOf) {
    foreach (var asynchronously in new[] { true, false }) {
      var context = new UnreleasableContext();
      var log = new Warnings();
      var lens = create(context, log);
      await Assert.That(loggerFactoryOf(lens)).IsSameReferenceAs(log);

      await _disposeAsync(lens, asynchronously);
      await _disposeAsync(lens, asynchronously);

      await Assert.That(context.Releases).IsEqualTo(1).Because("a release that failed is not tried again");
      await Assert.That(log.Entries).Count().IsEqualTo(1);
      var (level, message, exception) = log.Entries[0];
      await Assert.That(level).IsEqualTo(LogLevel.Warning);
      await Assert.That(message).Contains(owner).And.Contains(nameof(UnreleasableContext));
      await Assert.That(exception).IsSameReferenceAs(context.Failure);
    }
  }

  [Test]
  [MethodDataSource(nameof(Owners))]
  public async Task AFailedRelease_WithNowhereToReportIt_IsThrownAsync(
      string owner, Func<DbContext, ILoggerFactory?, object> create, Func<object, ILoggerFactory?> loggerFactoryOf) {
    foreach (var asynchronously in new[] { true, false }) {
      var context = new UnreleasableContext();
      var lens = create(context, null);
      await Assert.That(loggerFactoryOf(lens)).IsNull();

      var thrown = await Assert.That(async () => await _disposeAsync(lens, asynchronously)).Throws<InvalidOperationException>()
        .Because($"an {owner} without a logger factory never hides a failure");

      await Assert.That(thrown).IsSameReferenceAs(context.Failure);
    }
  }

  private static async Task _disposeAsync(object lens, bool asynchronously) {
    if (asynchronously) {
      await ((IAsyncDisposable)lens).DisposeAsync();
    } else {
      ((IDisposable)lens).Dispose();
    }
  }

  private sealed class A;

  private sealed class B;

  private sealed class Contexts(DbContext context) : IDbContextFactory<DbContext> {
    public DbContext CreateDbContext() => context;
  }

  private sealed class UnreleasableContext() : DbContext(new DbContextOptionsBuilder().Options) {
    public InvalidOperationException Failure { get; } = new("The connection is still reading.");

    public int Releases { get; private set; }

    public override void Dispose() {
      Releases++;
      base.Dispose();
      throw Failure;
    }

    public override async ValueTask DisposeAsync() {
      Releases++;
      await base.DisposeAsync();
      throw Failure;
    }
  }

  private sealed class Warnings : ILoggerFactory, ILogger {
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception), exception));

    public void Dispose() {
      // Nothing held.
    }
  }
}
