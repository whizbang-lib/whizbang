// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;

// The query shapes under test are written the way a consumer writes them, culture-default comparisons and Count()
// included: each is a LINQ shape the translation has to keep, not code that runs in memory.
#pragma warning disable CA1304, CA1307, CA1309, CA1310, CA1311, CA1862, RCS1077, RCS1098, RCS1155, S2971

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>The model of the scope query parity fixture.</summary>
[SuppressIndexAdvisory("parity fixture of four rows: each query runs on both mappings and compares the rows")]
public class ScopeParityModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Every scope query the library and its consumers write selects the same rows from a row whose scope is one converted
/// value (dotnet/efcore#40026, #3297) as from the complex-property mapping it replaces, and the shapes that no longer
/// translate are the ones documented.
/// </summary>
/// <remarks>
/// One table, seeded once through the complex mapping, read through both: the complex mapping is the reference, so a
/// shape that selects different rows on the converted scope fails here with both answers.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeQueryRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeMembers.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class ConvertedScopeQueryParityTests : EFCoreTestBase {
  private const string TABLE = "wh_per_scope_query_parity";

  private sealed class ParityContext(DbContextOptions<ParityContext> options, bool converted) : DbContext(options) {
    public bool Converted { get; } = converted;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      // The scope table functions, as every generated context maps them (ConfigureWhizbangInfrastructure).
      PerspectiveScopeTables.Map(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<ScopeParityModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        entity.Property(e => e.Version).HasColumnName("version");
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        if (Converted) {
          PerspectiveScopeMapping.Map(entity);
        } else {
          // The reference: the mapping every row had before #3297.
          entity.ComplexProperty(e => e.Scope, s => {
            s.ToJson("scope");
            s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
          });
        }
      });
    }
  }

  private sealed class MappingCacheKeyFactory : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((ParityContext)context).Converted, designTime);
  }

  private ParityContext _context(bool converted) {
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
    dataSourceBuilder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    var options = new DbContextOptionsBuilder<ParityContext>()
      .UseNpgsql(dataSourceBuilder.Build(), npgsql => npgsql.UseWhizbangFunctions())
      .ReplaceService<IModelCacheKeyFactory, MappingCacheKeyFactory>()
      .Options;
    return new ParityContext(options, converted);
  }

  private static readonly string[] _aliceOrSales = ["user:alice", "group:sales"];
  private static readonly HashSet<string> _aliceOrSalesSet = ["user:alice", "group:sales"];

  private static IEnumerable<PerspectiveScope> _scopes() => [
    new() { TenantId = "tenant-a", UserId = "alice", AllowedPrincipals = ["user:alice"], Extensions = [new("region", "north")] },
    new() { TenantId = "tenant-a", UserId = "bob", OrganizationId = "org-a", AllowedPrincipals = ["group:sales", "user:bob"],
      Extensions = [new("region", "south"), new("tier", "gold")] },
    new() { TenantId = "tenant-b", CustomerId = "customer-b", AllowedPrincipals = [], Extensions = [new("region", null)] },
    new() { UserId = "carol", AllowedPrincipals = ["user:carol"], Extensions = [new("owner", "carol")], IsSystem = true },
  ];

  private async Task _seedAsync() {
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      await using var command = connection.CreateCommand();
      command.CommandText = $"CREATE TABLE {TABLE} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, " +
        "scope jsonb NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version int NOT NULL)";
      await command.ExecuteNonQueryAsync();
    }

    await using var context = _context(converted: false);
    foreach (var scope in _scopes()) {
      context.Add(new PerspectiveRow<ScopeParityModel> {
        Id = TrackedGuid.New(),
        Data = new ScopeParityModel { Name = scope.UserId ?? "none" },
        Metadata = new PerspectiveMetadata { EventType = "event-a" },
        Scope = scope,
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Version = 1,
      });
    }
    await context.SaveChangesAsync();
  }

  private async Task<(List<string> Complex, List<string> Converted, string Sql)> _bothAsync(
      Func<IQueryable<PerspectiveRow<ScopeParityModel>>, IQueryable<PerspectiveRow<ScopeParityModel>>> shape) {
    await using var complex = _context(converted: false);
    await using var converted = _context(converted: true);
    var fromComplex = await shape(complex.Set<PerspectiveRow<ScopeParityModel>>()).Select(r => r.Data.Name).OrderBy(n => n).ToListAsync();
    var convertedQuery = shape(converted.Set<PerspectiveRow<ScopeParityModel>>());
    var fromConverted = await convertedQuery.Select(r => r.Data.Name).OrderBy(n => n).ToListAsync();
    return (fromComplex, fromConverted, convertedQuery.ToQueryString());
  }

  private async Task _assertSameRowsAsync(
      string expectedOperator,
      Func<IQueryable<PerspectiveRow<ScopeParityModel>>, IQueryable<PerspectiveRow<ScopeParityModel>>> shape) {
    var (complex, converted, sql) = await _bothAsync(shape);

    await Assert.That(complex.Count).IsGreaterThan(0).Because("a parity check that selects nothing proves nothing");
    await Assert.That(converted).IsEquivalentTo(complex).Because("the converted scope's SQL was: " + sql);
    await Assert.That(sql).Contains(expectedOperator, StringComparison.Ordinal);
  }

  /// <summary>A scalar member reads through the provider's own extraction, the SQL the complex mapping produced.</summary>
  [Test]
  public async Task ScalarMembers_SelectTheSameRowsAsync() {
    await _seedAsync();
    var tenant = "tenant-a";

    await _assertSameRowsAsync("->> 't'", q => q.Where(r => r.Scope.TenantId == tenant));
    await _assertSameRowsAsync("->> 'u'", q => q.Where(r => r.Scope.UserId == "alice"));
    await _assertSameRowsAsync("->> 'o'", q => q.Where(r => r.Scope.OrganizationId == "org-a"));
    await _assertSameRowsAsync("->> 'c'", q => q.Where(r => r.Scope.CustomerId == "customer-b"));
    await _assertSameRowsAsync("->> 't'", q => q.Where(r => r.Scope.TenantId == null));
    await _assertSameRowsAsync("->> 'sys'", q => q.Where(r => r.Scope.IsSystem));
    await _assertSameRowsAsync("ORDER BY", q => q.OrderBy(r => r.Scope.TenantId).Take(2));
  }

  /// <summary>
  /// A string member or method of a scalar member reads the member as the complex mapping did, <c>scope -&gt;&gt; 't'</c>,
  /// and applies to that text: the length is <c>length(...)</c>, never a path one level deeper (<c>#&gt;&gt; '{t,Length}'</c>,
  /// which reads a key no scope has and matches nothing).
  /// </summary>
  [Test]
  public async Task StringOperationsOnScalarMembers_SelectTheSameRowsAsync() {
    await _seedAsync();
    var length = 8;

    await _assertSameTextRowsAsync("length(", q => q.Where(r => r.Scope.TenantId!.Length == length));
    await _assertSameTextRowsAsync("length(", q => q.Where(r => r.Scope.UserId!.Length > 3));
    await _assertSameTextRowsAsync("length(", q => q.Where(r => r.Scope.OrganizationId!.Length == 5));
    await _assertSameTextRowsAsync("length(", q => q.Where(r => r.Scope.CustomerId!.Length == 10));
    await _assertSameTextRowsAsync("upper(", q => q.Where(r => r.Scope.TenantId!.ToUpper() == "TENANT-A"));
    await _assertSameTextRowsAsync("lower(", q => q.Where(r => r.Scope.UserId!.ToLower() == "bob"));
    await _assertSameTextRowsAsync("->> 't'", q => q.Where(r => r.Scope.TenantId!.StartsWith("tenant")));
    await _assertSameTextRowsAsync("->> 't'", q => q.Where(r => r.Scope.TenantId!.EndsWith("-b")));
    await _assertSameTextRowsAsync("->> 'u'", q => q.Where(r => r.Scope.UserId!.Contains("ar")));
    await _assertSameTextRowsAsync("->> 't'", q => q.Where(r => r.Scope.TenantId!.Substring(0, 6) == "tenant"));
    await _assertSameTextRowsAsync("->> 'u'", q => q.Where(r => r.Scope.UserId!.Trim() == "alice"));
  }

  private async Task _assertSameTextRowsAsync(
      string expectedOperator,
      Func<IQueryable<PerspectiveRow<ScopeParityModel>>, IQueryable<PerspectiveRow<ScopeParityModel>>> shape) {
    var (_, _, sql) = await _bothAsync(shape);

    await _assertSameRowsAsync(expectedOperator, shape);
    await Assert.That(sql).DoesNotContain("#>>", StringComparison.Ordinal)
      .Because("a string member of the text is not a path into the scope: " + sql);
  }

  /// <summary>The library's principal filters, and the function that takes the principals member.</summary>
  [Test]
  public async Task PrincipalFilters_SelectTheSameRowsAsync() {
    await _seedAsync();
    var principals = new HashSet<SecurityPrincipalId> { SecurityPrincipalId.User("alice"), SecurityPrincipalId.Group("sales") };
    var values = new List<string> { "user:carol" };

    await _assertSameRowsAsync("?|", q => q.FilterByPrincipals(principals));
    await _assertSameRowsAsync("?|", q => q.FilterByUserOrPrincipals("carol", principals));
    await _assertSameRowsAsync("?|", q => q.Where(r => EF.Functions.AllowedPrincipalsContainsAny(r.Scope.AllowedPrincipals, _aliceOrSales)));
    await _assertSameRowsAsync("?|", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => values.Contains(p))));
    await _assertSameRowsAsync("?|", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => Enumerable.Contains(_aliceOrSales, p))));
    // An array's Contains as the compiler binds it under C# 14, over a span: the same marker as the explicit call.
    await _assertSameRowsAsync("?|", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => _aliceOrSales.Contains(p))));
    await _assertSameRowsAsync("?|", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => _aliceOrSalesSet.Contains(p))));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.AllowedPrincipals.Contains("user:bob")));
    await _assertSameRowsAsync("@>", q => q.Where(r => Enumerable.Contains(r.Scope.AllowedPrincipals, "user:bob")));
  }

  /// <summary>An extension matched by key, by value, by both, and by a null value, in each spelling.</summary>
  [Test]
  public async Task ExtensionMatches_SelectTheSameRowsAsync() {
    await _seedAsync();
    var region = "region";

    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key == "tier")));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => e.Value == "north")));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key == region && e.Value == "south")));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => "south" == e.Value && region == e.Key)));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key == "region" && e.Value == null)));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key.Equals("tier"))));
    await _assertSameRowsAsync("@>", q => q.Where(r => r.Scope.Extensions.Any(e => string.Equals(e.Key, "tier"))));
  }

  /// <summary>Counting and emptiness of either collection.</summary>
  [Test]
  public async Task CollectionSizes_SelectTheSameRowsAsync() {
    await _seedAsync();

    await _assertSameRowsAsync("jsonb_array_length", q => q.Where(r => r.Scope.Extensions.Count == 2));
    await _assertSameRowsAsync("jsonb_array_length", q => q.Where(r => r.Scope.AllowedPrincipals.Count() == 1));
    await _assertSameRowsAsync("jsonb_array_length", q => q.Where(r => r.Scope.Extensions.Any()));
    await _assertSameRowsAsync("jsonb_array_length", q => q.Where(r => !r.Scope.AllowedPrincipals.Any()));
  }

  /// <summary>
  /// Any other predicate over the scope's extensions, read through the extensions table function: operators other than
  /// equality, inequality, alternatives, a member of the row inside the predicate, and the other element operators.
  /// </summary>
  [Test]
  public async Task AnyExtensionPredicate_SelectsTheSameRowsAsync() {
    await _seedAsync();

    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key.StartsWith("re"))));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Any(e => e.Value != "north")));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Any(e => e.Key == "tier" || e.Value == "north")));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Any(e => e.Value == r.Data.Name)));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.All(e => e.Value != null)));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Count(e => e.Key == "region") == 1));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Where(e => e.Key != "tier").Any(e => e.Value == "south")));
    await _assertSameRowsAsync("wh_scope_extensions", q => q.Where(r => r.Scope.Extensions.Select(e => e.Value).Contains("gold")));
  }

  /// <summary>Any other predicate over the scope's allowed principals, read through the principals table function.</summary>
  [Test]
  public async Task AnyPrincipalPredicate_SelectsTheSameRowsAsync() {
    await _seedAsync();

    await _assertSameRowsAsync("wh_scope_allowed_principals", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => p.StartsWith("group:"))));
    await _assertSameRowsAsync("wh_scope_allowed_principals", q => q.Where(r => r.Scope.AllowedPrincipals.All(p => p.StartsWith("user:"))));
    await _assertSameRowsAsync("wh_scope_allowed_principals", q => q.Where(r => r.Scope.AllowedPrincipals.Any(p => p.EndsWith(r.Data.Name))));
    await _assertSameRowsAsync("wh_scope_allowed_principals", q => q.Where(r => r.Scope.AllowedPrincipals.Select(p => p.Length).Any(n => n > 9)));
    await _assertSameRowsAsync("wh_scope_allowed_principals", q => q.Where(r => r.Scope.AllowedPrincipals.Count(p => p != "user:bob") == 1));
  }

  /// <summary>A projection of either collection returns the same values, in the same order.</summary>
  [Test]
  public async Task ProjectionsOfTheCollections_ReturnTheSameValuesAsync() {
    await _seedAsync();
    await using var complex = _context(converted: false);
    await using var converted = _context(converted: true);

    static IQueryable<string> keys(IQueryable<PerspectiveRow<ScopeParityModel>> rows) =>
      rows.OrderBy(r => r.Data.Name).Select(r => r.Data.Name + ":" + string.Join(",", r.Scope.Extensions.Select(e => e.Key)));
    static IQueryable<int> userPrincipals(IQueryable<PerspectiveRow<ScopeParityModel>> rows) =>
      rows.OrderBy(r => r.Data.Name).Select(r => r.Scope.AllowedPrincipals.Count(p => p.StartsWith("user:")));

    var complexKeys = await keys(complex.Set<PerspectiveRow<ScopeParityModel>>()).ToListAsync();
    var convertedKeys = keys(converted.Set<PerspectiveRow<ScopeParityModel>>());
    await Assert.That(await convertedKeys.ToListAsync()).IsEquivalentTo(complexKeys, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the converted scope's SQL was: " + convertedKeys.ToQueryString());

    var complexCounts = await userPrincipals(complex.Set<PerspectiveRow<ScopeParityModel>>()).ToListAsync();
    var convertedCounts = userPrincipals(converted.Set<PerspectiveRow<ScopeParityModel>>());
    await Assert.That(await convertedCounts.ToListAsync()).IsEquivalentTo(complexCounts, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the converted scope's SQL was: " + convertedCounts.ToQueryString());

    var complexLists = await complex.Set<PerspectiveRow<ScopeParityModel>>().OrderBy(r => r.Data.Name)
      .Select(r => r.Scope.Extensions.Where(e => e.Value != null).Select(e => e.Value!).ToList()).ToListAsync();
    var convertedLists = await converted.Set<PerspectiveRow<ScopeParityModel>>().OrderBy(r => r.Data.Name)
      .Select(r => r.Scope.Extensions.Where(e => e.Value != null).Select(e => e.Value!).ToList()).ToListAsync();
    await Assert.That(convertedLists.Select(l => string.Join(",", l)))
      .IsEquivalentTo(complexLists.Select(l => string.Join(",", l)), TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }
}
