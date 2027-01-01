// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// #3318 against a real database, on each EF Core line: a filter on a list member of a perspective document is answered
/// by the GIN index on the data column, and returns exactly the rows the provider's own form returns, including for a
/// null value, a list holding a JSON null, a negation and a document without the list.
/// </summary>
/// <remarks>
/// The plans are read with sequential scans disabled, so the planner takes an index whenever the statement allows one:
/// the provider's form, a containment test of the extracted list, still scans, because no index on the column can
/// answer it, and the rewritten form reads the index. That makes the assertion a property of the statement rather than
/// of the table's size and statistics. Every result is compared with the provider's form written out in SQL, since both
/// spellings of the filter in LINQ are the same tree and would be rewritten alike.
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment#list-membership</docs>
[Category("Integration")]
[Category("Shard5")]
[SuppressMessage("Readability", "RCS1118:Mark local variable as const",
  Justification = "These locals are captured into an expression tree on purpose: a const local is inlined as a literal, which turns the parameterized filter under test into a constant one.")]
public class ListMembershipContainmentIntegrationTests {
  private const string TABLE = "wh_per_list_member";
  private const string INDEX = "idx_list_member_data";
  private const int ROWS = 500;

  [SuppressIndexAdvisory("the fixture compares an indexed containment filter with the provider's unindexed form")]
  public class TaggedModel {
    public string Title { get; init; } = string.Empty;
    public List<string> Tags { get; init; } = [];
    public int[] Ranks { get; init; } = [];
    public List<int?> Scores { get; init; } = [];
    public TaggedAddress Address { get; init; } = new();
  }

  public class TaggedAddress {
    public List<string> Zones { get; init; } = [];
  }

  private sealed class TaggedDbContext(DbContextOptions<TaggedDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<TaggedModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(p => p.Address);
        });
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      });

      modelBuilder.UseWhizbangJsonbContainment();
    }
  }

  private static string? _databaseName;
  private static string _connectionString = null!;

  /// <summary>The table, its GIN index on the document, the rows written through Entity Framework and three written in SQL.</summary>
  /// <remarks>
  /// The SQL rows are the shapes no model instance writes: a list holding a JSON null, a document without the list, and
  /// a document whose list is a JSON null. Each is where root containment and the provider's form could disagree.
  /// </remarks>
  [Before(Class)]
  public static async Task CreateAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("list_member", cancellationToken: cancellationToken);
    _databaseName = database.Name;
    _connectionString = PerTestDatabaseFactory.ForSetup(database.ConnectionString);

    await _execAsync($"""
      CREATE TABLE {TABLE} (
        id uuid PRIMARY KEY,
        created_at timestamptz NOT NULL,
        updated_at timestamptz NOT NULL,
        version integer NOT NULL,
        data jsonb NOT NULL,
        metadata jsonb NOT NULL,
        scope jsonb NOT NULL
      );
      CREATE INDEX {INDEX} ON {TABLE} USING gin (data);
      """, cancellationToken);

    await using (var seeding = _context()) {
      for (var i = 0; i < ROWS; i++) {
        var n = i.ToString(CultureInfo.InvariantCulture);
        seeding.Add(new PerspectiveRow<TaggedModel> {
          Id = TrackedGuid.NewRandom(),
          Data = new TaggedModel {
            Title = "item-" + n,
            Tags = ["tag-" + n, "common"],
            Ranks = [i],
            Scores = i % 100 == 0 ? [i, null] : [i],
            Address = new TaggedAddress { Zones = ["zone-" + n] },
          },
          Metadata = new PerspectiveMetadata { EventType = "Seeded" },
          Scope = new PerspectiveScope { TenantId = "tenant-1" },
          CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
          UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
          Version = 1,
        });
      }

      await seeding.SaveChangesAsync(cancellationToken);
    }

    await _execAsync($"""
      INSERT INTO {TABLE} (id, created_at, updated_at, version, data, metadata, scope)
      SELECT gen_random_uuid(), now(), now(), 1, d.data, shape.metadata, shape.scope
      FROM (VALUES
        (jsonb_build_object('Title', 'holds-a-null', 'Tags', jsonb_build_array(NULL::text, 'common'))),
        (jsonb_build_object('Title', 'without-the-list')),
        (jsonb_build_object('Title', 'a-null-list', 'Tags', 'null'::jsonb))
      ) AS d(data)
      CROSS JOIN (SELECT metadata, scope FROM {TABLE} LIMIT 1) shape;
      """, cancellationToken);

    // A statement of its own: VACUUM cannot run inside the batch above.
    await _execAsync($"VACUUM (ANALYZE) {TABLE}", cancellationToken);
  }

  /// <summary>Drops the class's database.</summary>
  [After(Class)]
  public static async Task DropAsync(CancellationToken cancellationToken) {
    if (Interlocked.Exchange(ref _databaseName, null) is { } database) {
      await PerTestDatabaseFactory.DropAsync(database, cancellationToken: cancellationToken);
    }
  }

  private static TaggedDbContext _context(PhysicalJsonbContainmentIntegrationTests.CommandCapture? capture = null) {
    var builder = new DbContextOptionsBuilder<TaggedDbContext>()
      // The shipped registration: the generated one calls both.
      .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (capture is not null) {
      builder.AddInterceptors(capture);
    }

    return new TaggedDbContext(builder.Options);
  }

  /// <summary>The filter's rows and the plan of the statement Entity Framework sent for it.</summary>
  private static async Task<(List<Guid> Ids, string Sql, string Plan)> _runAsync(
      System.Linq.Expressions.Expression<Func<PerspectiveRow<TaggedModel>, bool>> filter, CancellationToken cancellationToken) {
    var capture = new PhysicalJsonbContainmentIntegrationTests.CommandCapture();
    await using var db = _context(capture);
    var ids = await db.Set<PerspectiveRow<TaggedModel>>().Where(filter).Select(r => r.Id).ToListAsync(cancellationToken);
    var plan = await PhysicalJsonbContainmentIntegrationTests.PlanAsync(_connectionString, capture);
    return (ids, capture.Text, plan);
  }

  // ========================================
  // The index answers it
  // ========================================

  /// <summary>A list member containing a value is answered from the document's GIN index, with the provider's rows.</summary>
  [Test]
  [Timeout(120000)]
  public async Task AListMembershipFilter_IsAnsweredByTheDocumentIndexAsync(CancellationToken cancellationToken) {
    var tag = "tag-7";

    var (ids, sql, plan) = await _runAsync(r => r.Data.Tags.Contains(tag), cancellationToken);

    await Assert.That(plan).Contains(INDEX).Because(sql + "\n" + plan);
    await Assert.That(ids).IsEquivalentTo(await _providerFormAsync("data -> 'Tags'", "to_jsonb(@p::text)", tag, cancellationToken));
    await Assert.That(ids).Count().IsEqualTo(1);
  }

  /// <summary>A list of numbers, and a list in a nested object, reach the same index.</summary>
  [Test]
  [Timeout(120000)]
  public async Task ANumberListAndANestedList_AreAnsweredByTheDocumentIndexAsync(CancellationToken cancellationToken) {
    var rank = 7;
    var zone = "zone-7";

    var ranks = await _runAsync(r => r.Data.Ranks.Contains(rank), cancellationToken);
    var zones = await _runAsync(r => r.Data.Address.Zones.Contains(zone), cancellationToken);

    await Assert.That(ranks.Plan).Contains(INDEX).Because(ranks.Sql + "\n" + ranks.Plan);
    await Assert.That(zones.Plan).Contains(INDEX).Because(zones.Sql + "\n" + zones.Plan);
    await Assert.That(ranks.Ids).Count().IsEqualTo(1);
    await Assert.That(zones.Ids).IsEquivalentTo(
      await _providerFormAsync("data -> 'Address' -> 'Zones'", "to_jsonb(@p::text)", zone, cancellationToken));
  }

  // ========================================
  // The provider's rows, where the two forms could disagree
  // ========================================

  /// <summary>
  /// A value common to every list matches every row that has one, and neither the row without the list nor the row whose
  /// list is a JSON null.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task AValueEveryListHolds_MatchesTheProvidersRowsAsync(CancellationToken cancellationToken) {
    var tag = "common";

    var (ids, _, _) = await _runAsync(r => r.Data.Tags.Contains(tag), cancellationToken);

    await Assert.That(ids).IsEquivalentTo(await _providerFormAsync("data -> 'Tags'", "to_jsonb(@p::text)", tag, cancellationToken));
    await Assert.That(ids).Count().IsEqualTo(ROWS + 1);
  }

  /// <summary>
  /// A null value returns the rows whose list holds a JSON null, from the document index (#3322): never the row without
  /// the list, nor the row whose list is itself a JSON null. The provider's <c>to_jsonb(NULL)</c> was refused with 42804.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ANullValue_ReturnsTheRowsWhoseListHoldsANullAsync(CancellationToken cancellationToken) {
    string? tag = null;
    var holdsANull = await _holdingANullAsync(cancellationToken);

    var captured = await _runAsync(r => r.Data.Tags.Contains(tag!), cancellationToken);
    var literal = await _runAsync(r => r.Data.Tags.Contains(null!), cancellationToken);

    await Assert.That(holdsANull).Count().IsEqualTo(1);
    await Assert.That(captured.Ids).IsEquivalentTo(holdsANull).Because(captured.Sql);
    await Assert.That(captured.Plan).Contains(INDEX).Because(captured.Sql + "\n" + captured.Plan);
    await Assert.That(literal.Ids).IsEquivalentTo(holdsANull).Because(literal.Sql);
  }

  /// <summary>
  /// The positions the filter is not reshaped in answer a null too: negated, it returns every row whose list holds no
  /// null; projected, it is the row's own answer.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ANullValue_NegatedOrProjected_IsAnsweredAsync(CancellationToken cancellationToken) {
    string? tag = null;

    var negated = await _runAsync(r => !r.Data.Tags.Contains(tag!), cancellationToken);
    await using var db = _context();
    var projected = await db.Set<PerspectiveRow<TaggedModel>>()
      .Where(r => r.Data.Title == "holds-a-null" || r.Data.Title == "item-7")
      .Select(r => new { r.Data.Title, HoldsANull = r.Data.Tags.Contains(tag!) })
      .ToDictionaryAsync(r => r.Title, r => r.HoldsANull, cancellationToken);

    await Assert.That(negated.Ids.Count).IsEqualTo(await _countAsync(
      $"SELECT count(*) FROM {TABLE} WHERE NOT ((data -> 'Tags') @> '[null]')", cancellationToken)).Because(negated.Sql);
    await Assert.That(negated.Ids.Count).IsGreaterThanOrEqualTo(ROWS);
    await Assert.That(projected["holds-a-null"]).IsTrue();
    await Assert.That(projected["item-7"]).IsFalse();
  }

  /// <summary>A null in a list of nullable numbers, a value written through Entity Framework itself.</summary>
  [Test]
  [Timeout(120000)]
  public async Task ANullNumber_ReturnsTheRowsWhoseListHoldsANullAsync(CancellationToken cancellationToken) {
    int? score = null;

    var (ids, sql, _) = await _runAsync(r => r.Data.Scores.Contains(score), cancellationToken);

    await Assert.That(ids).IsEquivalentTo(await _idsAsync("data @> '{\"Scores\":[null]}'", cancellationToken)).Because(sql);
    await Assert.That(ids).Count().IsEqualTo(ROWS / 100);
  }

  private static Task<List<Guid>> _holdingANullAsync(CancellationToken cancellationToken) =>
    _idsAsync("data ->> 'Title' = 'holds-a-null'", cancellationToken);

  private static async Task<List<Guid>> _idsAsync(string where, CancellationToken cancellationToken) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand($"SELECT id FROM {TABLE} WHERE {where}", db);
    var ids = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      ids.Add(reader.GetGuid(0));
    }

    return ids;
  }

  /// <summary>
  /// Negated, the provider's form leaves out the row without the list and the row whose list is null (the test is null
  /// or false there, and NOT keeps it so), which root containment would have let through.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ANegatedFilter_MatchesTheProvidersRowsAsync(CancellationToken cancellationToken) {
    var tag = "tag-7";

    var (ids, _, _) = await _runAsync(r => !r.Data.Tags.Contains(tag), cancellationToken);

    await Assert.That(ids.Count).IsEqualTo(await _countAsync(
      $"SELECT count(*) FROM {TABLE} WHERE NOT ((data -> 'Tags') @> to_jsonb('tag-7'::text))", cancellationToken));
  }

  private static async Task<List<Guid>> _providerFormAsync(string list, string element, object value, CancellationToken cancellationToken) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand($"SELECT id FROM {TABLE} WHERE ({list}) @> {element}", db);
    command.Parameters.AddWithValue("p", value);
    var ids = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      ids.Add(reader.GetGuid(0));
    }

    return ids;
  }

  private static async Task<long> _countAsync(string sql, CancellationToken cancellationToken) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(sql, db);
    return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private static async Task _execAsync(string sql, CancellationToken cancellationToken) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync(cancellationToken);
  }
}
