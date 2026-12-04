// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Data.EFCore.Postgres;

using Whizbang.Testing.Integration.Tests;
using Whizbang.Testing.Integration.Tests.Generated;

namespace Whizbang.Testing.Tests.ReadModels;

/// <summary>
/// #2774: a test creates the real schema of the read models it names without a host, from the generated SQL the schema
/// pass runs: the table, and every side table and view the model's storage layout declares, and nothing else.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/ReadModelSchemaSelection.cs</code-under-test>
public class ReadModelSchemaTests {
  [Test]
  public async Task CreateSchema_ForNamedModels_BuildsTheirTablesSideTablesAndViews_AndNoOtherAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    await context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutArticle), typeof(LayoutNote)]);

    await using var connection = await database.DataSource.OpenConnectionAsync();
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_article")).IsTrue();
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_article__embedding_vectors")).IsTrue()
      .Because("the shared vector's table is part of the model's layout");
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_article__read")).IsTrue();
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_note")).IsTrue();
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_unnamed")).IsFalse()
      .Because("only the named read models are created");
  }

  [Test]
  public async Task CreateSchema_Twice_IsIdempotentAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    await context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutArticle)]);
    await context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutArticle)]);

    await using var connection = await database.DataSource.OpenConnectionAsync();
    await Assert.That(await ExistsAsync(connection, "wh_per_layout_article__read")).IsTrue();
  }

  [Test]
  public async Task CreateSchema_ForATypeThatIsNoReadModelOfTheContext_IsRefusedAsync() {
    await using var database = await LayoutDatabase.CreateAsync();
    await using var context = database.Context();

    var refusal = await Assert.That(() => context.CreateWhizbangReadModelSchemaAsync([typeof(LayoutTouched)]))
      .Throws<ArgumentException>();

    await Assert.That(refusal!.Message).Contains(nameof(LayoutTouched));
  }

  internal static async Task<bool> ExistsAsync(NpgsqlConnection connection, string relation) {
    await using var command = new NpgsqlCommand("SELECT to_regclass(@r) IS NOT NULL", connection);
    command.Parameters.AddWithValue("r", "public." + relation);
    return (bool)(await command.ExecuteScalarAsync())!;
  }
}
