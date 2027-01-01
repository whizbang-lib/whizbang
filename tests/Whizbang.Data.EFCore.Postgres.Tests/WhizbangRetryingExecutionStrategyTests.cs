// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The strategy the generated registration gives every context: which failures it retries, and that a caller's
/// cancellation is not one of them (#3271). The registration itself is covered by <see cref="AbandonedLensReadTests"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/WhizbangRetryingExecutionStrategy.cs</code-under-test>
[Category("Unit")]
[Category("Shard5")]
public class WhizbangRetryingExecutionStrategyTests {
  /// <summary>#3019: a transaction that met a pooled session left read-only fails once, with the session healed.</summary>
  [Test]
  public async Task AReadOnlySession_IsRetriedAsync() {
    await using var context = _context();
    var attempts = 0;

    var result = await _strategy(context).ExecuteAsync(
      _ => ++attempts == 1 ? throw _postgres(ReadOnlySessionHeal.READ_ONLY_SQL_STATE) : Task.FromResult(attempts), CancellationToken.None);

    await Assert.That(result).IsEqualTo(2);
  }

  [Test]
  public async Task ATransientFailureInsideAnUpdate_WhoseCallerCanceled_EndsCanceled_CarryingTheFailureAsync() {
    await using var context = _context();
    using var caller = new CancellationTokenSource();
    var interrupted = new DbUpdateException("The save failed.", new NpgsqlException("Exception while writing to stream", new IOException()));

    var failure = await Assert.That(async () => await _strategy(context).ExecuteAsync(async _ => {
      await caller.CancelAsync();
      throw interrupted;
    }, caller.Token)).Throws<OperationCanceledException>();

    await Assert.That(failure!.InnerException).IsSameReferenceAs(interrupted);
  }

  [Test]
  public async Task AFailureThatIsNotTransient_IsThrownAsItIs_ThoughTheCallerCanceledAsync() {
    await using var context = _context();
    using var caller = new CancellationTokenSource();

    var failure = await Assert.That(async () => await _strategy(context).ExecuteAsync(async _ => {
      await caller.CancelAsync();
      throw _postgres(PostgresErrorCodes.UniqueViolation);
    }, caller.Token)).Throws<PostgresException>();

    await Assert.That(failure!.SqlState).IsEqualTo(PostgresErrorCodes.UniqueViolation);
  }

  [Test]
  public async Task ANullOperation_IsRefusedAsync() {
    await using var context = _context();
    IExecutionStrategy strategy = _strategy(context);

    await Assert.That(async () => await strategy.ExecuteAsync<int, int>(0, null!, null, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  private static PostgresException _postgres(string sqlState) => new("the server's message", "ERROR", "ERROR", sqlState);

  private static WhizbangRetryingExecutionStrategy _strategy(DbContext context) =>
    (WhizbangRetryingExecutionStrategy)context.Database.CreateExecutionStrategy();

  private static DbContext _context() =>
    new(new DbContextOptionsBuilder<DbContext>()
      .UseNpgsql("Host=127.0.0.1;Database=never_connected", npgsql => npgsql.ExecutionStrategy(d => new WhizbangRetryingExecutionStrategy(d)))
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
}
