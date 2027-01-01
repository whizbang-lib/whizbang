// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Addressing;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2847 on the Dapper driver: the driver registers the Postgres consumer directory in place of the in-process one, and
/// it keeps the directory on the schema this driver migrates. The SQL itself is covered by the EF Core
/// <c>ConsumerDirectorySqlTests</c>; this locks the driver's side.
/// </summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
public class DapperConsumerDirectoryStoreTests : PostgresTestBase {
  [Test]
  public async Task TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync(CancellationToken cancellationToken) {
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    var store = provider.GetRequiredService<IConsumerDirectoryStore>();
    var instance = (Guid)TrackedGuid.New();
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync(cancellationToken);
      _ = await conn.ExecuteAsync("SELECT record_heartbeat(@instance, 'orders', 'host', 1, '{}'::jsonb)", new { instance });
    }

    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(instance, "orders", KeepSet.Create(["A, X"], []), 1), cancellationToken);
    var built = await store.BuildServiceKeepSetAsync("orders", TimeSpan.FromMinutes(15), cancellationToken);
    var stored = await store.RecordEntryAsync(new ConsumerDirectoryEntry("orders", ConsumerDirectoryKinds.CONSUMED, built.Generation,
      built.KeepSet.Fingerprint, built.ProtocolLevel, built.KeepSet.Types, built.KeepSet.Namespaces, Complete: false, TimeSpan.Zero), cancellationToken);
    var heard = await store.NoteHeardAsync("orders", ConsumerDirectoryKinds.CONSUMED, built.KeepSet.Fingerprint, 1, cancellationToken);
    var loaded = await store.LoadAsync(cancellationToken);

    await Assert.That(store).IsTypeOf<PgConsumerDirectoryStore>();
    await Assert.That(built.KeepSet.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(built.Changed).IsTrue();
    await Assert.That(stored).IsTrue();
    await Assert.That(heard).IsEqualTo(HeldHashComparison.Matches);
    await Assert.That(loaded.Single().Types).IsEquivalentTo(["A, X"]);
    await Assert.That(loaded.Single().Complete).IsFalse();
    await Assert.That(await store.RetireAsync("orders", cancellationToken)).IsTrue();
    _ = await store.RecordEntryAsync(loaded.Single(), cancellationToken);

    // A host that registers its configuration resolves the same store over it.
    var configured = new ServiceCollection().AddWhizbangPostgres(ConnectionString, Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    configured.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    await using var configuredProvider = configured.BuildServiceProvider();
    await Assert.That((await configuredProvider.GetRequiredService<IConsumerDirectoryStore>().LoadAsync(cancellationToken)).Single().ServiceName)
      .IsEqualTo("orders");
  }
}
