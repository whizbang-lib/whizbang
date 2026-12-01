// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Security;

namespace Whizbang.Core.Tests.Lenses;

/// <summary>
/// The in-memory judge of a row's scope against a scope filter (#2674), the check a fold on read makes of a model it
/// built in memory: the same rules the lens queries translate to SQL, so a stream model and a lens agree on what is
/// visible.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lenses/ScopeFilterMatcher.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
public class ScopeFilterMatcherTests {
  [Test]
  public async Task Matches_NoFilter_PassesAnyScope_EvenNoneAsync() {
    var filter = _filter(ScopeFilters.None);

    await Assert.That(ScopeFilterMatcher.Matches(filter, null)).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-b" })).IsTrue();
  }

  [Test]
  public async Task Matches_ARowWithNoScope_FailsAnyFilterAsync() {
    await Assert.That(ScopeFilterMatcher.Matches(_filter(ScopeFilters.Tenant, tenant: "tenant-a"), null)).IsFalse();
  }

  [Test]
  public async Task Matches_Tenant_PassesTheSameTenant_AndFailsAnotherOrNoneAsync() {
    var filter = _filter(ScopeFilters.Tenant, tenant: "tenant-a");

    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a" })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-b" })).IsFalse();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope())).IsFalse()
      .Because("a row with no stored tenant is not the caller's, as the lens's TenantId = @tenant finds no such row");
  }

  [Test]
  public async Task Matches_Tenant_IsCaseSensitive_AsTheLensComparisonIsAsync() {
    await Assert.That(ScopeFilterMatcher.Matches(
      _filter(ScopeFilters.Tenant, tenant: "tenant-a"), new PerspectiveScope { TenantId = "TENANT-A" })).IsFalse();
  }

  [Test]
  public async Task Matches_Organization_ComparesTheOrganizationAsync() {
    var filter = _filter(ScopeFilters.Tenant | ScopeFilters.Organization, tenant: "tenant-a", organization: "org-1");

    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", OrganizationId = "org-1" })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", OrganizationId = "org-2" })).IsFalse();
  }

  [Test]
  public async Task Matches_Customer_ComparesTheCustomerAsync() {
    var filter = _filter(ScopeFilters.Tenant | ScopeFilters.Customer, tenant: "tenant-a", customer: "cust-1");

    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", CustomerId = "cust-1" })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", CustomerId = "cust-2" })).IsFalse();
  }

  [Test]
  public async Task Matches_User_ComparesTheUserAsync() {
    var filter = _filter(ScopeFilters.Tenant | ScopeFilters.User, tenant: "tenant-a", user: "user-1");

    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", UserId = "user-1" })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a", UserId = "user-2" })).IsFalse();
  }

  [Test]
  public async Task Matches_Principal_PassesARowSharedWithAnyOfTheCallersPrincipalsAsync() {
    var filter = _filter(ScopeFilters.Tenant | ScopeFilters.Principal, tenant: "tenant-a",
      principals: [new SecurityPrincipalId("group:a"), new SecurityPrincipalId("group:b")]);

    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-a", AllowedPrincipals = ["group:z", "group:b"] })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-a", AllowedPrincipals = ["group:z"] })).IsFalse();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-a" })).IsFalse();
  }

  [Test]
  public async Task Matches_UserAndPrincipal_PassesTheUsersOwnRow_OrOneSharedWithThem_AndNeitherFailsAsync() {
    var filter = _filter(ScopeFilters.Tenant | ScopeFilters.User | ScopeFilters.Principal, tenant: "tenant-a", user: "user-1",
      principals: [new SecurityPrincipalId("group:a")]);

    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-a", UserId = "user-1" })).IsTrue()
      .Because("the user's own row");
    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-a", UserId = "user-2", AllowedPrincipals = ["group:a"] })).IsTrue()
      .Because("a row shared with the user");
    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-a", UserId = "user-2", AllowedPrincipals = ["group:z"] })).IsFalse();
    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { TenantId = "tenant-b", UserId = "user-1" })).IsFalse()
      .Because("the tenant is still required");
  }

  [Test]
  public async Task Matches_UserAndPrincipalWithoutOrLogic_RequiresBothAsync() {
    // ScopeFilterBuilder always ORs a user and a principal filter; a filter built by hand without it ANDs them, as the
    // lens's ApplyFilterInfo does.
    var filter = _filter(ScopeFilters.User | ScopeFilters.Principal, user: "user-1",
      principals: [new SecurityPrincipalId("group:a")]) with { UseOrLogicForUserAndPrincipal = false };

    await Assert.That(ScopeFilterMatcher.Matches(filter,
      new PerspectiveScope { UserId = "user-1", AllowedPrincipals = ["group:a"] })).IsTrue();
    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { UserId = "user-1" })).IsFalse();
  }

  [Test]
  public async Task Matches_AFlagWhoseValueIsMissing_DoesNotFilterOnIt_AsTheLensSkipsItAsync() {
    // The lens applies a field's filter only when its value is set; a filter built by hand without one checks nothing.
    var filter = new ScopeFilterInfo {
      Filters = ScopeFilters.Tenant | ScopeFilters.Organization | ScopeFilters.Customer | ScopeFilters.User | ScopeFilters.Principal,
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
    };

    await Assert.That(ScopeFilterMatcher.Matches(filter, new PerspectiveScope { TenantId = "tenant-b" })).IsTrue();
  }

  private static ScopeFilterInfo _filter(
      ScopeFilters filters, string? tenant = null, string? organization = null, string? customer = null, string? user = null,
      HashSet<SecurityPrincipalId>? principals = null) => new() {
        Filters = filters,
        TenantId = tenant,
        OrganizationId = organization,
        CustomerId = customer,
        UserId = user,
        SecurityPrincipals = principals ?? [],
        UseOrLogicForUserAndPrincipal = filters.HasFlag(ScopeFilters.User) && filters.HasFlag(ScopeFilters.Principal),
      };
}
