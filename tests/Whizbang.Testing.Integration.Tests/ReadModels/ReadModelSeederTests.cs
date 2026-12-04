// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres;

using Whizbang.Testing.Integration.Tests;
using Whizbang.Testing.Integration.Tests.Generated;

namespace Whizbang.Testing.Tests.ReadModels;

/// <summary>
/// #2774: rows seeded through the store land in whatever layout the model's attributes select, at full vector width
/// and in the thousands, and read back exactly; a seed the framework cannot write is refused loudly.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/ReadModelSeeder.cs</code-under-test>
public class ReadModelSeederTests {
  internal static float[] Vector(int seed) {
    var vector = new float[LayoutArticle.DIMENSIONS];
    for (var i = 0; i < vector.Length; i++) {
      vector[i] = (((seed * 31) + i) % 97) / 97f;
    }
    return vector;
  }

  internal static IEnumerable<ReadModelSeedRow<LayoutArticle>> Articles(int count, Func<int, int>? vectorOf = null) =>
    Enumerable.Range(0, count).Select(i => {
      var id = Guid.CreateVersion7();
      return new ReadModelSeedRow<LayoutArticle> {
        Id = id,
        Model = new LayoutArticle { Id = id, Title = $"article-{i}", Embedding = Vector(vectorOf?.Invoke(i) ?? i) },
      };
    });

  internal static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand(sql, connection);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  private static async Task<LayoutDbContext> _schemaAsync(LayoutDatabase database, params Type[] models) {
    var context = database.Context();
    await context.CreateWhizbangReadModelSchemaAsync(models);
    return context;
  }

  [Test]
  public async Task Seed_ASharedVectorModel_StoresEachVectorOnce_AndReadsBackBitExactAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = await _schemaAsync(database, typeof(LayoutArticle));
    var rows = Articles(4, i => i % 3).ToList();

    var written = await ReadModelSeeder.SeedAsync(context, rows);

    await using var connection = await database.DataSource.OpenConnectionAsync();
    await Assert.That(written).IsEqualTo(4);
    await Assert.That(await ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_article__embedding_vectors")).IsEqualTo(3L)
      .Because("two of the four rows hold the same vector, which the framework stores once");
    await Assert.That(await ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_article__store WHERE embedding IS NOT NULL")).IsEqualTo(0L)
      .Because("the seed went through the sharing, so the store's rows hold references");
    foreach (var row in rows) {
      await using var read = new NpgsqlCommand("SELECT embedding FROM wh_per_layout_article WHERE id = @id", connection);
      read.Parameters.AddWithValue("id", row.Id);
      var vector = ((Vector)(await read.ExecuteScalarAsync())!).ToArray();
      await Assert.That(vector.Select(BitConverter.SingleToInt32Bits)).IsEquivalentTo(row.Model.Embedding!.Select(BitConverter.SingleToInt32Bits),
        TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
  }

  [Test]
  public async Task Seed_ThousandsOfFullWidthRows_LandEveryRowAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = await _schemaAsync(database, typeof(LayoutArticle));

    var written = await ReadModelSeeder.SeedAsync(context, Articles(2000), batchSize: 500);

    await using var connection = await database.DataSource.OpenConnectionAsync();
    await Assert.That(written).IsEqualTo(2000);
    await Assert.That(await ScalarAsync<long>(connection, "SELECT count(*) FROM wh_per_layout_article__read WHERE embedding IS NOT NULL")).IsEqualTo(2000L);
  }

  [Test]
  public async Task Seed_APlainModel_ReadsBackThroughTheContext_AndASecondSeedOfAnIdOverwritesItAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = await _schemaAsync(database, typeof(LayoutNote));
    var id = Guid.CreateVersion7();

    await ReadModelSeeder.SeedAsync(context, [new ReadModelSeedRow<LayoutNote> { Id = id, Model = new LayoutNote { Id = id, Text = "first" } }]);
    await ReadModelSeeder.SeedAsync(context, [new ReadModelSeedRow<LayoutNote> {
      Id = id, Model = new LayoutNote { Id = id, Text = "second" }, Scope = new PerspectiveScope { TenantId = "tenant-1" },
    }]);

    await using var reader = database.Context();
    var row = await reader.Set<PerspectiveRow<LayoutNote>>().AsNoTracking().SingleAsync(r => r.Id == id);
    await Assert.That(row.Data.Text).IsEqualTo("second");
    await Assert.That(row.Scope.TenantId).IsEqualTo("tenant-1");
  }

  [Test]
  public async Task Seed_ARowTheDatabaseRefuses_IsRefusedLoudly_NamingTheRowAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = await _schemaAsync(database, typeof(LayoutArticle));
    var id = Guid.CreateVersion7();
    var narrow = new ReadModelSeedRow<LayoutArticle> { Id = id, Model = new LayoutArticle { Id = id, Embedding = [1f, 2f] } };

    var refusal = await Assert.That(() => ReadModelSeeder.SeedAsync(context, [narrow])).Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains(id.ToString());
    await Assert.That(refusal.InnerException).IsNotNull().Because("what the database reported travels with the refusal");
  }

  private sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public override DateTimeOffset GetUtcNow() => now;
  }

  [Test]
  public async Task Seed_WithAClock_StampsTheRowsSystemTimesFromItAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = await _schemaAsync(database, typeof(LayoutNote));
    var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    var id = Guid.CreateVersion7();

    await ReadModelSeeder.SeedAsync(context, [new ReadModelSeedRow<LayoutNote> { Id = id, Model = new LayoutNote { Id = id } }],
      timeProvider: new FixedClock(at));

    await using var connection = await database.DataSource.OpenConnectionAsync();
    await Assert.That(await ScalarAsync<DateTime>(connection, "SELECT sys_created_at FROM wh_per_layout_note")).IsEqualTo(at.UtcDateTime);
  }

  private sealed class NoPerspectiveModel;

  private sealed class OtherContextModel;

  [Test]
  public async Task Seed_AModelWithNoGeneratedPerspective_IsRefusedAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    var refusal = await Assert.That(() => ReadModelSeeder.SeedAsync(context, Array.Empty<ReadModelSeedRow<NoPerspectiveModel>>()))
      .Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains(nameof(NoPerspectiveModel));
  }

  [Test]
  public async Task Seed_AModelThatIsNoReadModelOfTheContext_IsRefusedAsync() {
    PerspectiveRowForms.Register<OtherContextModel>(static _ => null, static m => m);
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    var refusal = await Assert.That(() => ReadModelSeeder.SeedAsync(context, Array.Empty<ReadModelSeedRow<OtherContextModel>>()))
      .Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains(nameof(LayoutDbContext));
  }

  [Test]
  public async Task Seed_ThroughAContextThatDoesNotWriteThroughNpgsql_IsRefusedAsync() {
    var options = new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.CreateVersion7().ToString()).Options;
    await using var context = new DbContext(options);
    var id = Guid.CreateVersion7();

    var refusal = await Assert.That(() => ReadModelSeeder.SeedAsync(context,
        [new ReadModelSeedRow<LayoutNote> { Id = id, Model = new LayoutNote { Id = id } }]))
      .Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains("Npgsql");
  }

  [Test]
  public async Task Seed_InvalidArguments_ThrowAsync() {
    var options = new DbContextOptionsBuilder<LayoutDbContext>().UseInMemoryDatabase(Guid.CreateVersion7().ToString()).Options;
    await using var context = new LayoutDbContext(options);

    await Assert.That(() => ReadModelSeeder.SeedAsync<LayoutNote>(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => ReadModelSeeder.SeedAsync<LayoutNote>(context, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ReadModelSeeder.SeedAsync<LayoutNote>(context, [], batchSize: 0)).Throws<ArgumentOutOfRangeException>();
  }
}
