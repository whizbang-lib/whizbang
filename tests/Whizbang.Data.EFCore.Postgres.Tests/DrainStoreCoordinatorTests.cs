// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The EF Core coordinator's storing fetch (#2958, round 6 D5) calls <c>fetch_inbox_batch_stored</c>: a held event the
/// claim left unstored is stored and returned, and a stream whose pass stepped aside is logged by name.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Shard5")]
public class DrainStoreCoordinatorTests : EFCoreTestBase {
  private sealed class ListLogger<T> : ILogger<T> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  [Test]
  public async Task FetchInboxBatchStored_StoresAHeldEventTheClaimLeftUnstored_AndReturnsItAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await LeaseAsync(conn, A, received);
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), JsonContextRegistry.CreateCombinedOptions());

    var rows = await coordinator.FetchInboxBatchStoredAsync([stream], A, 100, null, 10000);

    await Assert.That(rows.Select(r => r.MessageId)).IsEquivalentTo([received.MessageId]);
    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
  }

  [Test]
  public async Task FetchInboxBatchStored_AStreamWhosePassStepsAside_IsLoggedByNameAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var received = Received(stream);
    await StoreAsync(dbContext, conn, received);
    await LeaseAsync(conn, A, received);
    await using var claim = await OpenAsync(ConnectionString);
    await using var holding = await claim.BeginTransactionAsync();
    await using (var hold = claim.CreateCommand()) {
      hold.Transaction = holding;
      hold.CommandText = "SELECT pg_advisory_xact_lock(hashtext('wh_event_store:' || @s::text))";
      hold.Parameters.AddWithValue("s", stream);
      _ = await hold.ExecuteScalarAsync();
    }
    var logger = new ListLogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>>();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      CreateDbContext(), JsonContextRegistry.CreateCombinedOptions(), logger);

    var rows = await coordinator.FetchInboxBatchStoredAsync([stream], A, 100, null, 10000);

    await Assert.That(rows).IsEmpty();
    await Assert.That(logger.Entries.Any(e => e.Message.Contains(stream.ToString(), StringComparison.Ordinal)
      && e.Message.Contains("stepped aside", StringComparison.Ordinal))).IsTrue();
  }
}
