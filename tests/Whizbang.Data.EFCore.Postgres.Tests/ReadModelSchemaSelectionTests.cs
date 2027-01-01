// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The selection behind the generated <c>CreateWhizbangReadModelSchemaAsync</c> (#2774): each named model's table SQL,
/// once, in the order named, and a loud refusal of a model the context does not hold.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/ReadModelSchemaSelection.cs</code-under-test>
[Category("Shard3")]
public class ReadModelSchemaSelectionTests {
  private sealed class Orders;
  private sealed class OrderHistory;
  private sealed class Documents;
  private sealed class NotAReadModel;

  private static readonly (Type Model, string Table)[] _readModels = [
    (typeof(Orders), "wh_per_orders"),
    (typeof(OrderHistory), "wh_per_orders"),
    (typeof(Documents), "wh_per_documents"),
  ];

  private static readonly (string Name, string Sql)[] _entries = [
    ("wh_per_documents", "CREATE TABLE documents"),
    ("wh_per_orders", "CREATE TABLE orders"),
  ];

  [Test]
  public async Task Select_NamedModels_ReturnsEachTablesSqlOnce_InTheOrderNamedAsync() {
    var sql = ReadModelSchemaSelection.Select(
      [typeof(Documents), typeof(Orders), typeof(OrderHistory), typeof(Documents)], _readModels, _entries, "AppDbContext");

    await Assert.That(sql).IsEquivalentTo(["CREATE TABLE documents", "CREATE TABLE orders"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("two models over one table, or a model named twice, create the table once");
  }

  [Test]
  public async Task Select_AModelTheContextDoesNotHold_IsRefused_NamingItAndTheContextAsync() {
    var refusal = await Assert.That(() => ReadModelSchemaSelection.Select([typeof(NotAReadModel)], _readModels, _entries, "AppDbContext"))
      .Throws<ArgumentException>();

    await Assert.That(refusal!.Message).Contains(nameof(NotAReadModel));
    await Assert.That(refusal.Message).Contains("AppDbContext");
  }

  [Test]
  public async Task Select_AReadModelWhoseTableHasNoSchema_IsRefusedAsync() {
    var refusal = await Assert.That(() => ReadModelSchemaSelection.Select([typeof(Orders)], _readModels, [], "AppDbContext"))
      .Throws<InvalidOperationException>();

    await Assert.That(refusal!.Message).Contains("wh_per_orders");
  }

  [Test]
  public async Task Select_NullArguments_ThrowAsync() {
    await Assert.That(() => ReadModelSchemaSelection.Select(null!, _readModels, _entries, "c")).Throws<ArgumentNullException>();
    await Assert.That(() => ReadModelSchemaSelection.Select([], null!, _entries, "c")).Throws<ArgumentNullException>();
    await Assert.That(() => ReadModelSchemaSelection.Select([], _readModels, null!, "c")).Throws<ArgumentNullException>();
  }
}
