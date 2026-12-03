// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Generators.Shared.Models;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629: a row with a shared vector field is mapped to its read view, and the framework's own SQL addresses the table
/// under it, read from one helper; framework code that asked the model for the mapped table name directly would
/// address the view.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveRowTables.cs</code-under-test>
[Category("Shard5")]
public class PerspectiveRowTablesTests {
  private static readonly string[] _onlyTheHelper = ["src/Whizbang.Data.EFCore.Postgres/PerspectiveRowTables.cs"];

  [Test]
  public async Task TheAnnotation_IsTheOneTheGeneratorWritesAsync() {
    await Assert.That(PerspectiveRowTables.TABLE_ANNOTATION).IsEqualTo(SharedVectorSql.TABLE_ANNOTATION);
  }

  [Test]
  public async Task TableOf_ASharedRow_IsItsTable_AndAnyOtherRow_ItsMappedTableAsync() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new SharedVectorDbContext(new DbContextOptionsBuilder<SharedVectorDbContext>()
      .UseNpgsql("Host=unused", o => o.UseVector()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

    var shared = context.Model.FindEntityType(typeof(PerspectiveRow<SharedVectorDocument>))!;
    var inline = context.Model.FindEntityType(typeof(PerspectiveRow<InlineVectorDocument>))!;

    await Assert.That(shared.GetTableName()).IsEqualTo(SharedVectorDbContext.SHARED_CONTRACT + "__rw").Because("control: mapped to the write view");
    await Assert.That(PerspectiveRowTables.TableOf(shared)).IsEqualTo(SharedVectorDbContext.SHARED_TABLE);
    await Assert.That(PerspectiveRowTables.TableOf(inline)).IsEqualTo(SharedVectorDbContext.INLINE_TABLE);
  }

  [Test]
  public async Task StoreOf_AReadModelsName_IsTheStoreItsRowIsMappedTo_AndAnyOtherName_ItselfAsync() {
    await using var context = new SharedVectorDbContext(new DbContextOptionsBuilder<SharedVectorDbContext>()
      .UseNpgsql("Host=unused", o => o.UseVector()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

    await Assert.That(PerspectiveRowTables.StoreOf<SharedVectorDocument>(context, SharedVectorDbContext.SHARED_CONTRACT))
      .IsEqualTo(SharedVectorDbContext.SHARED_TABLE).Because("#2773: a caller names the read model; its rows are in its store");
    await Assert.That(PerspectiveRowTables.StoreOf<SharedVectorDocument>(context, SharedVectorDbContext.SHARED_TABLE))
      .IsEqualTo(SharedVectorDbContext.SHARED_TABLE);
    await Assert.That(PerspectiveRowTables.StoreOf<InlineVectorDocument>(context, SharedVectorDbContext.INLINE_TABLE))
      .IsEqualTo(SharedVectorDbContext.INLINE_TABLE).Because("a row mapped to a table under the name given keeps it");
    await Assert.That(PerspectiveRowTables.StoreOf<string>(context, "wh_per_unmapped"))
      .IsEqualTo("wh_per_unmapped").Because("a model the context does not map has no store to resolve to");
    await Assert.That(PerspectiveRowTables.StoreOf<SharedVectorDocument>(context, " ")).IsEqualTo(" ")
      .Because("a blank name reaches the writer, which declines it");
  }

  [Test]
  public async Task NoFrameworkCode_AsksTheModelForARowsMappedTableName_ButTheHelperAsync() {
    var root = _findRepoRoot();
    var callers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && l.Contains("GetTableName()", StringComparison.Ordinal)))
      .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
      .Order(StringComparer.Ordinal)
      .ToList();

    await Assert.That(callers).IsEquivalentTo(_onlyTheHelper)
      .Because("a row with a shared vector field is mapped to its view; its table is read through PerspectiveRowTables.TableOf");
  }

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
        return dir;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate the repository root from AppContext.BaseDirectory");
  }
}
