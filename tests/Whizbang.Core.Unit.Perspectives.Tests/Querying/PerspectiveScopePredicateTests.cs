// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Core.Security;

namespace Whizbang.Core.Tests.Querying;

/// <summary>
/// The scope a perspective query source enforces, as a database-neutral predicate (#3166): the same filters the EF Core
/// lens applies (tenant, organization, customer, user, principals, and the user-or-principal rule), written so every
/// engine and every dialect renders them, ahead of anything a request asks for.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Querying/PerspectiveScopePredicate.cs</code-under-test>
public class PerspectiveScopePredicateTests {
  private static ScopeFilterInfo _info(
      ScopeFilters filters, string? tenant = null, string? user = null, string? org = null, string? customer = null,
      string[]? principals = null, bool userOrPrincipal = false) => new() {
        Filters = filters,
        TenantId = tenant,
        UserId = user,
        OrganizationId = org,
        CustomerId = customer,
        SecurityPrincipals = (principals ?? []).Select(p => new SecurityPrincipalId(p)).ToHashSet(),
        UseOrLogicForUserAndPrincipal = userOrPrincipal,
      };

  private static QueryComparison _key(QueryPredicate predicate) => (QueryComparison)predicate;

  [Test]
  public async Task TheEngineSwitch_DefaultsToTheWhizbangSqlEngineAsync() {
    await Assert.That(new WhizbangCoreOptions().QueryEngine).IsEqualTo(QueryEngine.WhizbangSql);
  }

  [Test]
  public async Task NoFilters_IsNoPredicateAsync() {
    await Assert.That(PerspectiveScopePredicate.From(_info(ScopeFilters.None))).IsNull();
  }

  [Test]
  public async Task Tenant_ComparesTheStoredTenantKeyAsync() {
    var predicate = PerspectiveScopePredicate.From(_info(ScopeFilters.Tenant, tenant: "tenant-a"));

    var all = (QueryAllOf)predicate!;
    var tenant = _key(all.Operands.Single());
    await Assert.That(tenant.Member.Part).IsEqualTo(PerspectiveRowPart.Scope);
    await Assert.That(tenant.Member.Members.Single().JsonKey).IsEqualTo("t");
    await Assert.That(tenant.Operator).IsEqualTo(QueryComparisonOperator.Equal);
    await Assert.That(tenant.Value).IsEqualTo("tenant-a");
  }

  [Test]
  public async Task EachIdentifyingFilter_ComparesItsKeyAndSkipsAMissingValueAsync() {
    var predicate = (QueryAllOf)PerspectiveScopePredicate.From(_info(
      ScopeFilters.Tenant | ScopeFilters.Organization | ScopeFilters.Customer | ScopeFilters.User,
      tenant: null, user: "user-a", org: "org-a", customer: "customer-a"))!;

    var keys = predicate.Operands.Select(o => _key(o).Member.Members.Single().JsonKey).ToList();
    await Assert.That(keys).IsEquivalentTo(["o", "c", "u"]);
  }

  [Test]
  public async Task Principals_OverlapTheStoredPrincipalsAsync() {
    var predicate = (QueryAllOf)PerspectiveScopePredicate.From(_info(ScopeFilters.Principal, principals: ["group:a", "user:b"]))!;

    var overlap = (QueryOverlap)predicate.Operands.Single();
    await Assert.That(overlap.Member.Members.Single().JsonKey).IsEqualTo("ap");
    await Assert.That(overlap.Values).IsEquivalentTo(["group:a", "user:b"]);
  }

  [Test]
  public async Task UserOrPrincipal_IsOneDisjunctionAsync() {
    var predicate = (QueryAllOf)PerspectiveScopePredicate.From(_info(
      ScopeFilters.Tenant | ScopeFilters.User | ScopeFilters.Principal, tenant: "tenant-a", user: "user-a",
      principals: ["group:a"], userOrPrincipal: true))!;

    var either = (QueryAnyOf)predicate.Operands[1];
    await Assert.That(_key(either.Operands[0]).Value).IsEqualTo("user-a");
    await Assert.That(either.Operands[1]).IsTypeOf<QueryOverlap>();
  }

  [Test]
  public async Task UserOrPrincipal_WithOnlyOneSide_IsThatSideAloneAsync() {
    var onlyUser = (QueryAllOf)PerspectiveScopePredicate.From(_info(
      ScopeFilters.User | ScopeFilters.Principal, user: "user-a", userOrPrincipal: true))!;
    var onlyPrincipal = (QueryAllOf)PerspectiveScopePredicate.From(_info(
      ScopeFilters.User | ScopeFilters.Principal, principals: ["group:a"], userOrPrincipal: true))!;

    await Assert.That(_key(onlyUser.Operands.Single()).Value).IsEqualTo("user-a");
    await Assert.That(onlyPrincipal.Operands.Single()).IsTypeOf<QueryOverlap>();
  }

  [Test]
  public async Task AFilterWithNothingToCompare_RestrictsNothing_AsTheEFCoreLensDecidesItAsync() {
    // The EF Core lens applies a principal filter only when the caller has principals, and a user filter only with a user.
    var noPrincipals = (QueryAllOf)PerspectiveScopePredicate.From(_info(ScopeFilters.Principal))!;
    var neither = (QueryAllOf)PerspectiveScopePredicate.From(_info(
      ScopeFilters.User | ScopeFilters.Principal, userOrPrincipal: true))!;

    await Assert.That(noPrincipals.Operands).IsEmpty();
    await Assert.That(neither.Operands).IsEmpty();
  }

  [Test]
  public async Task QueryNever_IsOneInstanceAsync() {
    await Assert.That(QueryNever.Instance).IsSameReferenceAs(QueryNever.Instance);
  }

  [Test]
  public async Task TheRowsMembers_NameTheirStoredKeysAndColumnsAsync() {
    await Assert.That(PerspectiveRowMembers.Scope.Single(m => m.Name == "TenantId").JsonKey).IsEqualTo("t");
    await Assert.That(PerspectiveRowMembers.Scope.Single(m => m.Name == "AllowedPrincipals").Shape).IsEqualTo(PerspectiveQueryMemberShape.List);
    await Assert.That(PerspectiveRowMembers.Metadata.Single(m => m.Name == "EventType").JsonKey).IsEqualTo("EventType");
    await Assert.That(PerspectiveRowMembers.ColumnOf("Id")).IsEqualTo("id");
    await Assert.That(PerspectiveRowMembers.ColumnOf("CreatedAt")).IsEqualTo("created_at");
    await Assert.That(PerspectiveRowMembers.ColumnOf("UpdatedAt")).IsEqualTo("updated_at");
    await Assert.That(PerspectiveRowMembers.ColumnOf("Version")).IsEqualTo("version");
    await Assert.That(PerspectiveRowMembers.ColumnOf("Data")).IsNull();
  }

  [Test]
  public async Task TheScopeAndMetadataMembers_MatchTheTypesTheyDescribeAsync() {
    // Every serialized member, under the key the serializer writes it with, so the hand-written lists cannot drift.
    static IEnumerable<(string Name, string Key)> serialized(Type type) =>
      type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(p => p.GetMethod is not null && p.GetIndexParameters().Length == 0
          && System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>(p)
            is not { Condition: System.Text.Json.Serialization.JsonIgnoreCondition.Always })
        .Select(p => (p.Name, (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>(p)?.Name) ?? p.Name));

    await Assert.That(PerspectiveRowMembers.Scope.Select(m => (m.Name, m.JsonKey)))
      .IsEquivalentTo(serialized(typeof(PerspectiveScope)));
    await Assert.That(PerspectiveRowMembers.Metadata.Select(m => (m.Name, m.JsonKey)))
      .IsEquivalentTo(serialized(typeof(PerspectiveMetadata)));
  }
}
