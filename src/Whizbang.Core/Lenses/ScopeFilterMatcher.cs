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
  internal static bool Matches(ScopeFilterInfo filter, PerspectiveScope? scope) => throw new NotImplementedException();
}
