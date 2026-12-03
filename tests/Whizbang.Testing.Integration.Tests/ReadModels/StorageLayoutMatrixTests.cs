// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Pgvector;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Testing.ReadModels;

using Whizbang.Testing.Integration.Tests;
using Whizbang.Testing.Integration.Tests.Generated;

namespace Whizbang.Testing.Tests.ReadModels;

/// <summary>
/// #2774: one test body run under every storage layout a read model can be in, reached through the framework's own
/// conversions; and the reproduction of #2773, a raw query of the base column that reads nothing once rows convert.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/ReadModels/StorageLayoutMatrix.cs</code-under-test>
public class StorageLayoutMatrixTests {
  private const int ROWS = 6;

  private static Task _runAsync(
      LayoutDatabase database, LayoutDbContext context, Func<StorageLayout, CancellationToken, Task> body, int rows = ROWS,
      IReadOnlyList<ReadModelSeedRow<LayoutArticle>>? seed = null) =>
    StorageLayoutMatrix.RunAsync(
      database.DataSource,
      ct => context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutArticle)], cancellationToken: ct),
      ct => ReadModelSeeder.SeedAsync(context, seed ?? ReadModelSeederTests.Articles(rows), cancellationToken: ct),
      body);

  private static async Task<(string State, long Inline, long Referenced)> _stateAsync(NpgsqlConnection connection) => (
    await ReadModelSeederTests.ScalarAsync<string>(connection,
      "SELECT state FROM wh_shared_vector_fields WHERE table_name = 'wh_per_layout_article__store'"),
    await ReadModelSeederTests.ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_article__store WHERE embedding IS NOT NULL"),
    await ReadModelSeederTests.ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_article__store WHERE embedding_hash IS NOT NULL"));

  [Test]
  public async Task Matrix_RunsTheBodyUnderEveryLayout_InOrder_EachTheLayoutItNamesAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();
    var seen = new List<(StorageLayout Layout, (string State, long Inline, long Referenced) Stored)>();

    await _runAsync(database, context, async (layout, ct) => {
      await using var connection = await database.DataSource.OpenConnectionAsync(ct);
      seen.Add((layout, await _stateAsync(connection)));
    });

    await Assert.That(seen.Select(s => s.Layout)).IsEquivalentTo(StorageLayoutMatrix.All, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(seen[0].Stored).IsEqualTo(("converting_in", (long)ROWS, 0L)).Because("written before sharing, then sharing turned on");
    await Assert.That(seen[1].Stored).IsEqualTo(("converting_in", ROWS / 2L, ROWS / 2L)).Because("half the rows converted");
    await Assert.That(seen[2].Stored).IsEqualTo(("shared", 0L, (long)ROWS));
    await Assert.That(seen[3].Stored).IsEqualTo(("converted_out", (long)ROWS, 0L)).Because("sharing turned off and every row moved back");
  }

  [Test]
  public async Task Matrix_ARawQueryOfTheReadModel_ReadsEveryRowAndItsExactVector_UnderEveryLayout_Fixing2773Async() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();
    var seed = ReadModelSeederTests.Articles(ROWS).ToList();
    var expected = seed.ToDictionary(r => r.Id, r => r.Model.Embedding!);
    var layouts = 0;

    // #2773: before the read contract, the base column emptied as rows converted and this query silently lost them.
    await _runAsync(database, context, async (_, ct) => {
      await using var connection = await database.DataSource.OpenConnectionAsync(ct);
      await using var read = new NpgsqlCommand(
        "SELECT id, embedding FROM wh_per_layout_article WHERE embedding IS NOT NULL", connection);
      await using var reader = await read.ExecuteReaderAsync(ct);
      var rows = 0;
      while (await reader.ReadAsync(ct)) {
        await Assert.That(reader.GetFieldValue<Vector>(1).ToArray().Select(BitConverter.SingleToInt32Bits))
          .IsEquivalentTo(expected[reader.GetGuid(0)].Select(BitConverter.SingleToInt32Bits), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        rows++;
      }
      await Assert.That(rows).IsEqualTo(ROWS).Because("a consumer's raw SQL reads every row it seeded, whatever the layout");
      layouts++;
    }, seed: seed);

    await Assert.That(layouts).IsEqualTo(StorageLayoutMatrix.All.Count);
  }

  [Test]
  public async Task Matrix_ARawQueryOfTheStoresBaseColumn_StillReadsNothingOnceRowsConvert_SoTheMatrixSeesLayoutsAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    var failure = await Assert.That(() => _runAsync(database, context, async (_, ct) => {
      await using var connection = await database.DataSource.OpenConnectionAsync(ct);
      var withVector = await ReadModelSeederTests.ScalarAsync<long>(connection,
        "SELECT count(*) FROM wh_per_layout_article__store WHERE embedding IS NOT NULL");
      await Assert.That(withVector).IsEqualTo((long)ROWS);
    })).Throws<StorageLayoutMatrixException>();

    await Assert.That(failure!.Layouts).IsEquivalentTo([StorageLayout.MidConversion, StorageLayout.Converted],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the store is internal: its layout changes, which is exactly what the read contract hides");
  }

  [Test]
  public async Task Matrix_TheReadView_ReadsEveryVectorExactly_UnderEveryLayoutAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();
    var layouts = 0;
    var seed = ReadModelSeederTests.Articles(ROWS).ToList();
    var expected = seed.ToDictionary(r => r.Id, r => r.Model.Embedding!);

    await _runAsync(database, context, async (_, ct) => {
      await using var connection = await database.DataSource.OpenConnectionAsync(ct);
      await using var read = new NpgsqlCommand("SELECT id, embedding FROM wh_per_layout_article__read", connection);
      await using var reader = await read.ExecuteReaderAsync(ct);
      var rows = 0;
      while (await reader.ReadAsync(ct)) {
        var vector = reader.GetFieldValue<Vector>(1).ToArray();
        await Assert.That(vector.Select(BitConverter.SingleToInt32Bits))
          .IsEquivalentTo(expected[reader.GetGuid(0)].Select(BitConverter.SingleToInt32Bits), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        rows++;
      }
      await Assert.That(rows).IsEqualTo(ROWS);
      layouts++;
    }, seed: seed);

    await Assert.That(layouts).IsEqualTo(4);
  }

  [Test]
  public async Task Matrix_AModelWithNoStorageOption_RunsTheBodyUnderEveryLayoutNameAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();
    var counts = new List<long>();

    await StorageLayoutMatrix.RunAsync(
      database.DataSource,
      ct => context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutNote)], cancellationToken: ct),
      ct => ReadModelSeeder.SeedAsync(context, [new ReadModelSeedRow<LayoutNote> { Id = Guid.CreateVersion7(), Model = new LayoutNote { Text = "n" } }], cancellationToken: ct),
      async (_, ct) => {
        await using var connection = await database.DataSource.OpenConnectionAsync(ct);
        counts.Add(await ReadModelSeederTests.ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_note"));
      });

    await Assert.That(counts).IsEquivalentTo([1L, 1L, 1L, 1L]);
  }

  [Test]
  public async Task Matrix_FewerThanTwoRowsToConvert_IsRefused_RatherThanCallingOneLayoutAnotherAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    var refusal = await Assert.That(() => _runAsync(database, context, (_, _) => Task.CompletedTask, rows: 1))
      .Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains("wh_per_layout_article__store.embedding");
  }

  [Test]
  public async Task Matrix_ACanceledBody_StopsTheMatrix_RatherThanCountingAsAFailureAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();
    var calls = 0;

    await Assert.That(() => _runAsync(database, context, (_, _) => {
      calls++;
      throw new OperationCanceledException();
    })).Throws<OperationCanceledException>();

    await Assert.That(calls).IsEqualTo(1);
  }

  [Test]
  public async Task Matrix_InvalidArguments_ThrowAsync() {
    await using var dataSource = NpgsqlDataSource.Create("Host=unused");
    static Task Step(CancellationToken _) => Task.CompletedTask;
    static Task Body(StorageLayout _, CancellationToken __) => Task.CompletedTask;

    await Assert.That(() => StorageLayoutMatrix.RunAsync(null!, Step, Step, Body)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageLayoutMatrix.RunAsync(dataSource, null!, Step, Body)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageLayoutMatrix.RunAsync(dataSource, Step, null!, Body)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageLayoutMatrix.RunAsync(dataSource, Step, Step, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageLayoutMatrix.RunAsync(dataSource, Step, Step, Body, schema: " ")).Throws<ArgumentException>();
  }
}
