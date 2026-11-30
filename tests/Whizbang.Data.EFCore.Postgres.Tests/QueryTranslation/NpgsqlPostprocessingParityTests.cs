// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// #2677: Whizbang's query postprocessor runs everything Npgsql's runs (type mapping, unnest, set-operation typing and
/// tree pruning), then its own rewrites. Before, it derived from the relational postprocessor, so query shapes Npgsql
/// translates failed only on a Whizbang context, with "Expression '@ids' in the SQL tree does not have a type mapping
/// assigned".
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/Containment/ContainmentPostprocessor.cs</code-under-test>
/// <docs>contributors/perspective-query-pipeline</docs>
[Category("Integration")]
[Category("Shard1")]
public class NpgsqlPostprocessingParityTests {

  private string? _databaseName;
  private string _connectionString = string.Empty;

  public sealed class Row {
    public Guid Id { get; set; }
    public int N { get; set; }
    public string Name { get; set; } = string.Empty;
    public int[] Tags { get; set; } = [];
  }

  private sealed class RowContext(DbContextOptions<RowContext> options) : DbContext(options) {
    public DbSet<Row> Rows => Set<Row>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Row>(e => e.ToTable("parity_rows"));
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("pg_parity")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString;
    await using var context = _context(whizbang: false);
    await context.Database.EnsureCreatedAsync();
    for (var n = 1; n <= 5; n++) {
      context.Rows.Add(new Row { Id = Guid.CreateVersion7(), N = n, Name = "row" + n, Tags = [n, n + 2] });
    }
    await context.SaveChangesAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private RowContext _context(bool whizbang) => new(new DbContextOptionsBuilder<RowContext>()
    .UseNpgsql(_connectionString, npgsql => {
      if (whizbang) {
        npgsql.UseWhizbangFunctions();
      }
    })
    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
    .Options);

  /// <summary>The query shapes over a parameter collection <c>ids</c>, each answered as text so two contexts' answers compare.</summary>
  private static readonly Dictionary<string, Func<RowContext, int[], Task<string>>> _shapes = new(StringComparer.Ordinal) {
    ["count of a parameter collection, correlated"] = async (c, ids) => _text(await c.Rows
      .Where(r => ids.Count(i => i > r.N) > 1).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
#pragma warning disable RCS1077 // The Where, OrderBy, FirstOrDefault shape is the one #2677 reports; the translation is what is tested.
    ["first of an ordered, filtered parameter collection"] = async (c, ids) => _text(await c.Rows.OrderBy(r => r.N)
      .Select(r => ids.Where(i => i > r.N).OrderBy(i => i).FirstOrDefault()).ToListAsync()),
#pragma warning restore RCS1077
    ["contains over a parameter collection"] = async (c, ids) => _text(await c.Rows
      .Where(r => ids.Contains(r.N)).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
    ["any over a parameter collection"] = async (c, ids) => _text(await c.Rows
      .Where(r => ids.Any(i => i == r.N + 2)).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
    ["skip then contains over a parameter collection"] = async (c, ids) => _text(await c.Rows
      .Where(r => ids.Skip(1).Contains(r.N)).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
    ["an array column against a parameter collection"] = async (c, ids) => _text(await c.Rows
      .Where(r => r.Tags.Any(t => ids.Contains(t))).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
    ["an array column's length and element"] = async (c, ids) => _text(await c.Rows
      .Where(r => r.Tags.Length == 2 && r.Tags[1] > 4).OrderBy(r => r.N).Select(r => r.N).ToListAsync()),
    ["union of two projections"] = async (c, ids) => _text(await c.Rows.Where(r => r.N < 2).Select(r => r.N)
      .Union(c.Rows.Where(r => r.N > 4).Select(r => r.N)).OrderBy(n => n).ToListAsync()),
    ["concat with a null on one side"] = async (c, ids) => _text(await c.Rows.Where(r => r.N < 3).Select(r => (int?)r.N)
      .Concat(c.Rows.Where(r => r.N > 4).Select(r => (int?)null)).OrderBy(n => n).ToListAsync()),
    ["concat of a string and a null string"] = async (c, ids) => _text(await c.Rows.Where(r => r.N == 1).Select(r => r.Name)
      .Concat(c.Rows.Where(r => r.N == 2).Select(r => (string?)null)!).OrderBy(n => n).ToListAsync()),
    ["except of two projections"] = async (c, ids) => _text(await c.Rows.Select(r => r.N)
      .Except(c.Rows.Where(r => ids.Contains(r.N)).Select(r => r.N)).OrderBy(n => n).ToListAsync()),
    ["a parameter collection joined to rows"] = async (c, ids) => _text(await c.Rows
      .Where(r => ids.Where(i => i < 6).Max() == r.N).Select(r => r.N).ToListAsync()),
  };

  private static string _text<T>(IEnumerable<T> values) => string.Join(",", values.Select(v => v?.ToString() ?? "null"));

  private static async Task<string> _answerAsync(RowContext context, string shape) {
    try {
      // A captured local, so the collection is sent as a parameter (@ids), the form #2677 reports.
      int[] ids = [1, 3, 5, 7];
      return await _shapes[shape](context, ids);
    } catch (InvalidOperationException e) {
      return "threw: " + e.Message;
    }
  }

  /// <summary>The two shapes #2677 names, on a Whizbang context.</summary>
  [Test]
  public async Task TheShapesThatLackedATypeMapping_AreAnsweredOnAWhizbangContextAsync() {
    await using var context = _context(whizbang: true);

    var counted = await _answerAsync(context, "count of a parameter collection, correlated");
    var first = await _answerAsync(context, "first of an ordered, filtered parameter collection");

    await Assert.That(counted).IsEqualTo("1,2,3,4").Because("ids greater than N number more than one for N below 5");
    await Assert.That(first).IsEqualTo("3,3,5,5,7");
  }

  /// <summary>Every shape is answered on a Whizbang context exactly as on a plain Npgsql one.</summary>
  [Test]
  public async Task EveryShape_IsAnsweredAsOnAPlainNpgsqlContextAsync() {
    var differ = new List<string>();
    foreach (var shape in _shapes.Keys) {
      await using var plain = _context(whizbang: false);
      await using var whizbang = _context(whizbang: true);
      var (expected, actual) = (await _answerAsync(plain, shape), await _answerAsync(whizbang, shape));
      if (expected.StartsWith("threw", StringComparison.Ordinal)) {
        differ.Add($"{shape}: plain Npgsql {expected}");
      } else if (expected != actual) {
        differ.Add($"{shape}: plain {expected}, Whizbang {actual}");
      }
    }

    await Assert.That(differ).IsEmpty();
  }
}
