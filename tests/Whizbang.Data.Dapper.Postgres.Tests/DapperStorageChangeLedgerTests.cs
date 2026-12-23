// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.StorageChanges;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3241 on the Dapper driver: the driver registers the Postgres storage change ledger in place of the in-process one, on
/// the schema this driver migrates. The SQL itself is covered by the EF Core <c>StorageChangeLedgerSqlTests</c>.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
public class DapperStorageChangeLedgerTests : PostgresTestBase {
  [Test]
  public async Task TheLedger_KeepsPositionsAndDispatchedIds_OnTheDapperSchemaAsync(CancellationToken cancellationToken) {
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    services.AddWhizbangStorageChanges();
    await using var provider = services.BuildServiceProvider();
    var ledger = provider.GetRequiredService<IStorageChangeLedger>();

    var saved = await ledger.SaveAsync(new StorageChangeSave {
      Source = "feed",
      NextPosition = "after-1",
      ProviderEventIds = ["e1"],
      DispatchedAt = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
      PartitionCount = 4,
    }, _ => throw new InvalidOperationException("the ledger has a database"), cancellationToken);

    await Assert.That(saved.Outcome).IsEqualTo(StorageChangeSaveOutcome.Saved);
    await Assert.That(ledger).IsTypeOf<PgStorageChangeLedger>();
    await Assert.That(await ledger.ReadCursorAsync("feed", cancellationToken)).IsEqualTo("after-1");
    await Assert.That(await ledger.FindDispatchedAsync("feed", ["e1", "e2"], cancellationToken)).IsEquivalentTo(["e1"]);
  }
}
