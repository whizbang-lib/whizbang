// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lenses;

/// <summary>
/// Whether a row's scope passes a scope filter, judged in memory with the rules the lens queries translate to SQL
/// (#2674): what the fold on read checks a model it built in memory against.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/ScopeFilterMatcherTests.cs</tests>
internal static class ScopeFilterMatcher {
  /// <summary>Whether <paramref name="scope"/> passes <paramref name="filter"/>.</summary>
  /// <param name="filter">The filter, as <see cref="ScopeFilterBuilder.Build"/> builds it.</param>
  /// <param name="scope">The row's scope; null for a row with none.</param>
  /// <returns><see langword="true"/> when the row is visible through the filter.</returns>
  /// <remarks>
  /// Mirrors the lens's filter composition: each field is compared only when the filter carries a value for it (ordinal,
  /// as SQL equality on text is), a principal filter passes a row shared with any of the caller's principals, and a user
  /// and a principal filter built together pass the user's own row or one shared with them. A row with no scope passes
  /// no filter but the empty one.
  /// </remarks>
  internal static bool Matches(ScopeFilterInfo filter, PerspectiveScope? scope) {
    if (filter.IsEmpty) {
      return true;
    }
    if (scope is null) {
      return false;
    }
    if (!_fieldMatches(filter, ScopeFilters.Tenant, filter.TenantId, scope.TenantId)
        || !_fieldMatches(filter, ScopeFilters.Organization, filter.OrganizationId, scope.OrganizationId)
        || !_fieldMatches(filter, ScopeFilters.Customer, filter.CustomerId, scope.CustomerId)) {
      return false;
    }
    var hasUser = filter.Filters.HasFlag(ScopeFilters.User) && filter.UserId is not null;
    var hasPrincipal = filter.Filters.HasFlag(ScopeFilters.Principal) && filter.SecurityPrincipals.Count > 0;
    var userMatches = !hasUser || string.Equals(scope.UserId, filter.UserId, StringComparison.Ordinal);
    var principalMatches = !hasPrincipal || _sharedWithCaller(filter, scope);
    return filter.UseOrLogicForUserAndPrincipal && hasUser && hasPrincipal
      ? userMatches || principalMatches
      : userMatches && principalMatches;
  }

  private static bool _fieldMatches(ScopeFilterInfo filter, ScopeFilters field, string? wanted, string? stored) =>
    !filter.Filters.HasFlag(field) || wanted is null || string.Equals(stored, wanted, StringComparison.Ordinal);

  private static bool _sharedWithCaller(ScopeFilterInfo filter, PerspectiveScope scope) =>
    scope.AllowedPrincipals.Exists(allowed => filter.SecurityPrincipals.Contains(new Security.SecurityPrincipalId(allowed)));
}
