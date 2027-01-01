// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// Issue #2686 on the Dapper driver: a promoted field whose declared <c>ColumnName</c> has upper-case letters is the
/// column PostgreSQL stores folded to lower case. Through the generated schema, the generated runner and the store:
/// the schema creates the folded column with its index and its length check and applies again cleanly, the runner
/// writes the columns, the store reloads a Split model from them, and SQL filters and sorts on them.
/// </summary>
/// <docs>fundamentals/perspectives/physical-fields#column-names</docs>
public class DapperMixedCaseColumnsTests : PostgresTestBase {
  private const string TABLE = "wh_per_dapper_mixed_case__store";

  private static readonly JsonSerializerOptions _jsonOptions = new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperMixedCaseJsonContext.Default,
      global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
  };

  private static KeyValuePair<string, string>[] _entries() => [..
    Whizbang.Generated.PerspectiveSchemas.Entries.Where(e => e.Key == nameof(DapperMixedCasePerspective))];

  private Task _startAsync() => new PostgresSchemaInitializer(ConnectionString, _entries()).InitializeSchemaAsync();

  private DapperPostgresPerspectiveStore<DapperMixedCaseModel> _store() => new(ConnectionString, TABLE, _jsonOptions);

  private async Task _projectAsync(Guid streamId, string lane, int rank) {
    var services = new ServiceCollection();
    services.AddTransient<DapperMixedCasePerspective>();
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    var eventStore = new InMemoryEventStore();
    await eventStore.AppendAsync(streamId, new MessageEnvelope<DapperMixedCaseNoted> {
      MessageId = MessageId.New(),
      Payload = new DapperMixedCaseNoted { StreamId = streamId, Lane = lane, Rank = rank },
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = []
    });
    var runner = new DapperMixedCasePerspectiveRunner(
      provider, provider.GetRequiredService<ILogger<DapperMixedCasePerspectiveRunner>>(), eventStore, _store(),
      provider.GetRequiredService<IServiceScopeFactory>());

    var result = await runner.RunAsync(streamId, TABLE, null, CancellationToken.None);

    await Assert.That(result.EventsProcessed).IsEqualTo(1);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var db = new NpgsqlConnection(ConnectionString);
    await db.OpenAsync();
    return db;
  }

  /// <summary>
  /// The folded column, its index and its length check, and a schema applied a second time over them: the check's
  /// guard looks the constraint up by the name PostgreSQL stored.
  /// </summary>
  [Test]
  public async Task TheSchema_CreatesTheFoldedColumns_AndAppliesAgainAsync() {
    await _startAsync();
    await using (var db = await _openAsync()) {
      await db.ExecuteAsync($"DELETE FROM wh_schema_migrations WHERE file_name = 'perspective:{nameof(DapperMixedCasePerspective)}'");
    }

    await _startAsync();

    await using var read = await _openAsync();
    var columns = (await read.QueryAsync<string>(
      $"SELECT column_name FROM information_schema.columns WHERE table_name = '{TABLE}'")).ToList();
    await Assert.That(columns).Contains("lanecode");
    await Assert.That(columns).Contains("rankvalue");
    var indexes = (await read.QueryAsync<string>($"SELECT indexdef FROM pg_indexes WHERE tablename = '{TABLE}'")).ToList();
    await Assert.That(indexes.Any(d => d.Contains("btree (lanecode)", StringComparison.Ordinal))).IsTrue();
    var checks = await read.ExecuteScalarAsync<long>(
      $"SELECT count(*) FROM pg_constraint WHERE conrelid = '{TABLE}'::regclass AND pg_get_constraintdef(oid) LIKE '%length(lanecode) <= 40%'");
    await Assert.That(checks).IsEqualTo(1L);
  }

  /// <summary>
  /// A table an earlier release created gains its key column with a default PostgreSQL never writes into the older rows, so
  /// an empty column is added and dropped with it and pg_squeeze writes every column out (#3442). Applying the schema again
  /// adds nothing: a dropped column counts toward the 1,600 a table may have.
  /// </summary>
  [Test]
  public async Task TheSchema_LeavesAnEarlierReleasesTableSafeToSqueeze_AndApplyingItAgainAddsNoColumnAsync() {
    await _startAsync();
    await using var db = await _openAsync();
    await db.ExecuteAsync($"""
      DROP TABLE {TABLE} CASCADE;
      CREATE TABLE {TABLE} (
        id UUID NOT NULL DEFAULT gen_random_uuid() PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB,
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version BIGINT NOT NULL DEFAULT 0);
      INSERT INTO {TABLE} (data, metadata) VALUES (jsonb_build_object(), jsonb_build_object());
      """);
    var sql = Whizbang.Data.Postgres.CatalogCheckedDdl.Guard(_entries().Single().Value);

    await db.ExecuteAsync(sql);

    async Task<(int All, int Dropped)> attributesAsync() => (
      await db.ExecuteScalarAsync<int>($"SELECT relnatts::int FROM pg_class WHERE oid = '{TABLE}'::regclass"),
      await db.ExecuteScalarAsync<int>($"SELECT count(*)::int FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attisdropped"));
    var added = await attributesAsync();
    await Assert.That(await db.ExecuteScalarAsync<bool>(
      $"SELECT atthasmissing FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attname = 'deleted_id'")).IsTrue();
    await Assert.That(added.Dropped).IsEqualTo(1);
    await db.ExecuteAsync(sql);
    await db.ExecuteAsync(sql);
    await Assert.That(await attributesAsync()).IsEqualTo(added);
  }

  /// <summary>The runner writes the columns, the store reloads the Split model from them, and SQL filters and sorts.</summary>
  [Test]
  public async Task TheRunner_WritesTheColumns_TheStoreReadsThem_AndSqlFiltersAndSortsAsync() {
    await _startAsync();
    var (low, high, middle) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _projectAsync(low, "c", 3);
    await _projectAsync(high, "a", 9);
    await _projectAsync(middle, "b", 5);

    var model = await _store().GetByStreamIdAsync(high);
    await Assert.That(model!.Lane).IsEqualTo("a")
      .Because("a Split field lives only in its column, so the reload reads the folded column");
    await Assert.That(model.Rank).IsEqualTo(9);

    await using var db = await _openAsync();
    var byRank = (await db.QueryAsync<Guid>($"SELECT id FROM {TABLE} WHERE rankvalue > 3 ORDER BY rankvalue DESC")).ToList();
    await Assert.That(byRank).IsEquivalentTo([high, middle], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var byLane = (await db.QueryAsync<Guid>($"SELECT id FROM {TABLE} WHERE lanecode <> 'a' ORDER BY lanecode")).ToList();
    await Assert.That(byLane).IsEquivalentTo([middle, low], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }
}
