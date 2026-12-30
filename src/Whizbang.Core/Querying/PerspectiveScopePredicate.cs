// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Querying;

/// <summary>
/// The scope a caller may see, as a database-neutral predicate over the row's scope document (#3166): the filters the
/// EF Core lens applies, one for one, so every engine and every dialect enforces the same rows.
/// </summary>
/// <remarks>
/// A query source adds this ahead of the request's filter; a request cannot remove it, and an <c>or</c> in a request
/// cannot widen past it. A filter with nothing to compare (a user filter with no user, a principal filter with no
/// principals) restricts nothing, as the EF Core lens decides it.
/// </remarks>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Querying/PerspectiveScopePredicateTests.cs</tests>
public static class PerspectiveScopePredicate {
  /// <summary>The predicate for <paramref name="info"/>, or null when it filters nothing.</summary>
  /// <param name="info">The caller's scope filters.</param>
  /// <returns>The predicate, or null.</returns>
  public static QueryPredicate? From(ScopeFilterInfo info) {
    if (info.IsEmpty) {
      return null;
    }

    var operands = new List<QueryPredicate>();
    _equal(operands, info, ScopeFilters.Tenant, "TenantId", info.TenantId);
    _equal(operands, info, ScopeFilters.Organization, "OrganizationId", info.OrganizationId);
    _equal(operands, info, ScopeFilters.Customer, "CustomerId", info.CustomerId);

    // As the EF Core lens decides it: a user filter needs a user and a principal filter needs principals; the
    // user-or-principal rule applies only when both are there, and otherwise each present filter applies alone.
    var user = info.Filters.HasFlag(ScopeFilters.User) && info.UserId is not null ? _key("UserId", info.UserId) : null;
    var principal = info.Filters.HasFlag(ScopeFilters.Principal) && info.SecurityPrincipals is { Count: > 0 } principals
      ? new QueryOverlap(_path("AllowedPrincipals"), [.. principals.Select(p => p.Value)])
      : null;
    if (info.UseOrLogicForUserAndPrincipal && user is not null && principal is not null) {
      operands.Add(new QueryAnyOf([user, principal]));
    } else {
      if (user is not null) {
        operands.Add(user);
      }
      if (principal is not null) {
        operands.Add(principal);
      }
    }
    return new QueryAllOf(operands);
  }

  private static void _equal(List<QueryPredicate> operands, ScopeFilterInfo info, ScopeFilters filter, string member, string? value) {
    if (info.Filters.HasFlag(filter) && value is not null) {
      operands.Add(_key(member, value));
    }
  }

  private static QueryComparison _key(string member, string value) =>
    new(_path(member), QueryComparisonOperator.Equal, value);

  private static QueryMemberPath _path(string member) =>
    new(PerspectiveRowPart.Scope, [PerspectiveRowMembers.Scope.First(m => m.Name == member)]);

}
