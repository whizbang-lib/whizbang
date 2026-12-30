// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Querying;

/// <summary>
/// A stored lookup hash of an indexed protected member (#2918) equals one of the hashes of the values asked for: the
/// lookup an indexed sealed member answers, the plaintext never reaching the database.
/// </summary>
/// <param name="Member">The protected member.</param>
/// <param name="Hashes">The values' hashes; a null hash is a missing value.</param>
/// <param name="NotEqual">Whether the lookup asks for a member that is not equal (C#'s way: a missing member is not equal).</param>
/// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
public sealed record QueryProtectedLookup(QueryMemberPath Member, IReadOnlyList<string?> Hashes, bool NotEqual = false) : QueryPredicate;

/// <summary>
/// The protected-member guard of Whizbang's SQL engine (#3166, #2918): the rewrite every query source runs before a
/// dialect sees the query, so no request reaches a sealed member. A filter or an ordering over a member stored sealed is
/// refused; an equality, inequality or membership on an indexed sealed member becomes a comparison of its stored lookup
/// hash with the values' hashes. A plaintext member is queried as any other.
/// </summary>
/// <remarks>
/// The same decisions the EF Core lens makes (ProtectedQueryRewriter), made here because the SQL engine never builds a
/// LINQ expression for that rewriter to see. A member's storage resolves against the service's default, known to the
/// source when it runs.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#refused-queries</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Querying/PerspectiveProtectedQueryTests.cs</tests>
public static class PerspectiveProtectedQuery {
  private const string CIPHERTEXT_ONLY = "the database holds only its ciphertext";

  /// <summary><paramref name="query"/> with its protected members guarded.</summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="query">The query.</param>
  /// <param name="serviceDefault">The service's default projection storage.</param>
  /// <param name="hash">
  /// Hashes a value as an indexed member's lookup stores it; <see cref="ProtectedIndex.Hash"/> unless a test gives its own.
  /// </param>
  /// <param name="conversions">
  /// The members whose rows are not settled in the form the service writes (#3186), each guarded as sealed whatever its
  /// storage; none when not given.
  /// </param>
  /// <returns>The query, its lookups on indexed sealed members rewritten to compare hashes.</returns>
  /// <exception cref="ProtectedDataException">The query filters or orders on a member stored sealed in a way it cannot answer.</exception>
  public static PerspectiveQuery Guard(
      Type model, PerspectiveQuery query, ProtectedStorage serviceDefault, Func<ProtectedMember, object?, Type, string?>? hash = null,
      ProtectedStorageConversions? conversions = null) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(query);
    if (!ProtectedTypes.Any) {
      return query;
    }
    var guard = new Guarded(model, serviceDefault, hash ?? ((member, value, type) => ProtectedIndex.Hash(member.DataClass, member.Purpose, value, type)),
      conversions ?? _settled);
    foreach (var order in query.Order) {
      if (order is QueryMemberOrder { Member: var member } && guard.SealedOf(member) is { } sealedMember) {
        throw _refused(model, sealedMember, "order", CIPHERTEXT_ONLY);
      }
    }
    if (query.Filter is not { } filter) {
      return query;
    }
    var rewritten = guard.Rewrite(filter);
    return ReferenceEquals(rewritten, filter) ? query : query with { Filter = rewritten };
  }

  // No conversion recorded: every member follows its own storage.
  private static readonly ProtectedStorageConversions _settled = new();

  private sealed class Guarded(
      Type model, ProtectedStorage serviceDefault, Func<ProtectedMember, object?, Type, string?> hash, ProtectedStorageConversions conversions) {
    public QueryPredicate Rewrite(QueryPredicate predicate) => predicate switch {
      QueryAllOf all => new QueryAllOf([.. all.Operands.Select(Rewrite)]),
      QueryAnyOf any => new QueryAnyOf([.. any.Operands.Select(Rewrite)]),
      QueryNot not => new QueryNot(Rewrite(not.Operand)),
      QueryComparison { Operator: QueryComparisonOperator.Equal or QueryComparisonOperator.NotEqual } c when SealedOf(c.Member) is { } m =>
        m.Indexed
          ? new QueryProtectedLookup(c.Member, [_hash(m, c.Value, c.Member)], c.Operator == QueryComparisonOperator.NotEqual)
          : throw _refused(model, m, "compare", CIPHERTEXT_ONLY),
      QueryMembership membership when SealedOf(membership.Member) is { } m =>
        m.Indexed
          ? new QueryProtectedLookup(membership.Member, [.. membership.Values.Select(v => _hash(m, v, membership.Member))])
          : throw _refused(model, m, "in", CIPHERTEXT_ONLY),
      QueryComparison c when SealedOf(c.Member) is { } m => throw _refused(model, m, "order", _reasonFor(m)),
      QueryTextMatch t when SealedOf(t.Member) is { } m => throw _refused(model, m, "match text in", _reasonFor(m)),
      QueryQuantified q => q with { Element = Rewrite(q.Element) },
      QuerySubtype s when s.Inner is not null => s with { Inner = Rewrite(s.Inner) },
      _ => predicate,
    };

    // The protected member a path ends at when it is stored sealed; null for any other member.
    public ProtectedMember? SealedOf(QueryMemberPath path) {
      if (path.Part != PerspectiveRowPart.Data || path.Members.Count == 0) {
        return null;
      }
      var owner = path.Members.Count == 1 ? model : path.Members[^2].Type;
      return ProtectedTypes.MemberOf(owner, path.Members[^1].Name) is { } member
        && conversions.QueryStorageOf(owner, member, serviceDefault) == ProtectedStorage.Ciphertext
        ? member
        : null;
    }

    private static string _reasonFor(ProtectedMember member) =>
      member.Indexed ? "an indexed member answers ==, != and in only" : CIPHERTEXT_ONLY;

    private string? _hash(ProtectedMember member, object? value, QueryMemberPath path) =>
      value is null ? null : hash(member, value, path.Leaf!.Type);
  }

  private static ProtectedDataException _refused(Type model, ProtectedMember member, string op, string reason) =>
    new($"{TypeNameFormatter.ForLog(model)}.{member.Name} is a protected member stored sealed; the query engine cannot '{op}' "
      + $"over it: {reason}. Store it with Storage = ProtectedStorage.Plaintext to query it, or mark it Indexed = true for "
      + "equality lookups (WHIZ152).");
}
