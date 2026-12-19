// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3216, the producer's lookup (<see cref="PostgresCompositeChildPositions"/>, <c>wh_composite_child_positions</c>): the
/// position of each event this service wrote and still holds, by id, the same facts a stored event goes out with: its
/// commit sequence once stamped (zero before) and the version it was appended at. An event this service received from
/// another, and an id it does not hold, answer nothing: the composite's receiver then places that child itself.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1510_EachCompositeChildGoesOutWithItsOriginPosition.sql</code-under-test>
[Category("Shard3")]
public class CompositeChildPositionsSqlTests : EFCoreTestBase {
  [Test]
  public async Task PositionsOf_AnswersEachEventThisServiceWrote_AndNothingElseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, "Orders.Contracts.LineAdded, Orders.Contracts", 0, null, "{}"),
      new TwoServiceEmit(stream, "Orders.Contracts.LineAdded, Orders.Contracts", 0, null, "{}"),
      new TwoServiceEmit(stream, "Orders.Contracts.LineAdded, Orders.Contracts", 0, null, "{}"));
    await using (var conn = new NpgsqlConnection(h.Origin.ConnectionString)) {
      await conn.OpenAsync();
      await using var unstamp = new NpgsqlCommand("UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = @id", conn);
      unstamp.Parameters.AddWithValue("id", ids[2]);
      await unstamp.ExecuteNonQueryAsync();
    }
    var received = (await h.DeliverAsync([ids[0]], withStreamVersion: true)).Single();
    var origin = new PostgresCompositeChildPositions(new PostgresArchiveConnection(_open(h.Origin.ConnectionString), Schema: null));
    var consumer = new PostgresCompositeChildPositions(new PostgresArchiveConnection(_open(h.Consumer.ConnectionString), Schema: null));
    var unknown = (Guid)TrackedGuid.New();

    var answered = await origin.PositionsOfAsync([ids[0], ids[1], ids[2], unknown]);
    var atTheConsumer = await consumer.PositionsOfAsync([received]);

    var stored = await _storedAsync(h.Origin.ConnectionString, ids);
    await Assert.That(answered.Keys).IsEquivalentTo(new[] { ids[0], ids[1], ids[2] });
    await Assert.That(answered[ids[0]]).IsEqualTo(new CompositeChildPosition(stored[0].Sequence!.Value, stored[0].Version));
    await Assert.That(answered[ids[1]]).IsEqualTo(new CompositeChildPosition(stored[1].Sequence!.Value, stored[1].Version));
    await Assert.That(answered[ids[2]]).IsEqualTo(new CompositeChildPosition(0, stored[2].Version))
      .Because("an event the stamper has not reached goes out with its version alone, as a stored event does (#2800)");
    await Assert.That(atTheConsumer).IsEmpty()
      .Because("a received event is another service's; its position there is not this service's to send");
    await Assert.That(await origin.PositionsOfAsync([])).IsEmpty();
    var schemaQualified = new PostgresCompositeChildPositions(new PostgresArchiveConnection(_open(h.Origin.ConnectionString), Schema: "public"));
    await Assert.That((await schemaQualified.PositionsOfAsync([ids[1]])).Keys).IsEquivalentTo(new[] { ids[1] })
      .Because("a store in a named schema is read through that schema");
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheLookup_TurnKeyAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    services.AddSingleton(new PostgresArchiveConnection(_open(ConnectionString), Schema: null));
    await using var provider = services.BuildServiceProvider();

    var lookup = provider.GetRequiredService<ICompositeChildPositions>();

    await Assert.That(lookup).IsTypeOf<PostgresCompositeChildPositions>();
    await Assert.That(await lookup.PositionsOfAsync([(Guid)TrackedGuid.New()])).IsEmpty();
  }

  private static Func<CancellationToken, ValueTask<NpgsqlConnection>> _open(string connectionString) => async ct => {
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(ct);
    return conn;
  };

  private static async Task<List<(long? Sequence, long Version)>> _storedAsync(string connectionString, Guid[] ids) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    var stored = new List<(long?, long)>();
    foreach (var id in ids) {
      await using var cmd = new NpgsqlCommand("SELECT commit_sequence, version FROM wh_event_store WHERE event_id = @id", conn);
      cmd.Parameters.AddWithValue("id", id);
      await using var reader = await cmd.ExecuteReaderAsync();
      await reader.ReadAsync();
      stored.Add((reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1)));
    }
    return stored;
  }
}
