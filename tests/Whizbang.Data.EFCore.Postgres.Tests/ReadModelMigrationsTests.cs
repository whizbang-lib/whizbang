// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2773, owner decision D4: the framework creates and changes every read model's store and contract itself, so a
/// consumer that scaffolds <c>dotnet ef migrations add</c> over a context holding read models gets no operation on any of
/// them: not for a new context, and not from a snapshot an earlier release scaffolded with the read model's table in it.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract#entity-framework-migrations</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/WhizbangIdMigrationsModelDiffer.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ReadModelMigrationsTests : EFCoreTestBase {
  [Test]
  public async Task AScaffoldOfANewContext_CreatesNoReadModelAsync() {
    await using var context = CreateDbContext();
    var model = context.GetService<IDesignTimeModel>().Model;

    var operations = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());

    await Assert.That(model.GetEntityTypes().Select(e => e.GetTableName()).Where(t => t?.StartsWith("wh_per_", StringComparison.Ordinal) == true))
      .IsNotEmpty().Because("the context holds read models, or the test proves nothing");
    await Assert.That(_readModelOperations(operations)).IsEmpty();
  }

  [Test]
  public async Task AScaffoldFromASnapshotThatHeldAReadModelsTable_DropsAndRenamesNothingAsync() {
    await using var context = CreateDbContext();
    var snapshot = new EarlierReadModelSnapshot().Model;
    var earlier = snapshot is IMutableModel mutable ? mutable.FinalizeModel() : snapshot;
    var initialized = context.GetService<IModelRuntimeInitializer>().Initialize(earlier, designTime: true, validationLogger: null);

    var operations = context.GetService<IMigrationsModelDiffer>().GetDifferences(
      initialized.GetRelationalModel(), context.GetService<IDesignTimeModel>().Model.GetRelationalModel());

    await Assert.That(_readModelOperations(operations)).IsEmpty()
      .Because("the earlier snapshot's table is the read model's, which the framework renamed to its store itself");
  }

  private static List<string> _readModelOperations(IReadOnlyList<MigrationOperation> operations) =>
    [.. operations.Select(o => o switch {
        TableOperation t => t.Name,
        DropTableOperation d => d.Name,
        RenameTableOperation r => r.Name + "->" + r.NewName,
        CreateIndexOperation i => i.Table,
        DropIndexOperation i => i.Table,
        ColumnOperation c => c.Table,
        DropColumnOperation c => c.Table,
        _ => null,
      })
      .Where(name => name?.StartsWith("wh_per_", StringComparison.Ordinal) == true)
      .Select(name => name!)];

  /// <summary>A snapshot an earlier release scaffolded, holding a read model's row under the read model's name.</summary>
  private sealed class EarlierReadModelSnapshot : ModelSnapshot {
    protected override void BuildModel(ModelBuilder modelBuilder) {
      modelBuilder
        .HasDefaultSchema("public")
        .HasAnnotation("ProductVersion", "10.0.15")
        .HasAnnotation("Relational:MaxIdentifierLength", 63);
      modelBuilder.Entity("Earlier.OrderRow", b => {
        b.Property<Guid>("Id").HasColumnType("uuid").HasColumnName("id");
        b.Property<string>("Data").IsRequired().HasColumnType("jsonb").HasColumnName("data");
        b.HasKey("Id");
        b.HasIndex("Data").HasDatabaseName("idx_order_data_gin");
        b.ToTable("wh_per_order", "public");
      });
    }
  }
}
