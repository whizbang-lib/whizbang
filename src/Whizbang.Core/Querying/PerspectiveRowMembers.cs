// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Querying;

/// <summary>
/// The members of a perspective row's framework parts as a query translates them (#3166): the scope document's and the
/// metadata document's members with the keys they are stored under, and the row's own columns.
/// </summary>
/// <remarks>
/// Written out rather than read from the types' attributes, so a translator reads no attribute at run time. A test pins
/// each list against the type it describes.
/// </remarks>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Querying/PerspectiveScopePredicateTests.cs</tests>
public static class PerspectiveRowMembers {
  private static PerspectiveQueryMember _scalar(string name, string key, Type type) =>
    new(name, key, type, PerspectiveQueryMemberShape.Scalar);

  /// <summary>The members of <see cref="PerspectiveScope"/>, under their stored keys.</summary>
  public static IReadOnlyList<PerspectiveQueryMember> Scope { get; } = [
    _scalar(nameof(PerspectiveScope.TenantId), "t", typeof(string)),
    _scalar(nameof(PerspectiveScope.CustomerId), "c", typeof(string)),
    _scalar(nameof(PerspectiveScope.UserId), "u", typeof(string)),
    _scalar(nameof(PerspectiveScope.OrganizationId), "o", typeof(string)),
    new(nameof(PerspectiveScope.AllowedPrincipals), "ap", typeof(List<string>), PerspectiveQueryMemberShape.List) {
      Element = _scalar("", "", typeof(string)),
    },
    _scalar(nameof(PerspectiveScope.IsSystem), "sys", typeof(bool)),
    _scalar(nameof(PerspectiveScope.IsDeclaredUnscoped), "dec", typeof(bool)),
    new(nameof(PerspectiveScope.Extensions), "ex", typeof(List<ScopeExtension>), PerspectiveQueryMemberShape.List) {
      Element = new("", "", typeof(ScopeExtension), PerspectiveQueryMemberShape.Composite) {
        Members = [_scalar(nameof(ScopeExtension.Key), "k", typeof(string)), _scalar(nameof(ScopeExtension.Value), "v", typeof(string))],
      },
    },
  ];

  /// <summary>The members of <see cref="PerspectiveMetadata"/>, under their stored keys.</summary>
  public static IReadOnlyList<PerspectiveQueryMember> Metadata { get; } = [
    _scalar(nameof(PerspectiveMetadata.EventType), nameof(PerspectiveMetadata.EventType), typeof(string)),
    _scalar(nameof(PerspectiveMetadata.EventId), nameof(PerspectiveMetadata.EventId), typeof(string)),
    _scalar(nameof(PerspectiveMetadata.Timestamp), nameof(PerspectiveMetadata.Timestamp), typeof(DateTime)),
    _scalar(nameof(PerspectiveMetadata.CorrelationId), nameof(PerspectiveMetadata.CorrelationId), typeof(string)),
    _scalar(nameof(PerspectiveMetadata.CausationId), nameof(PerspectiveMetadata.CausationId), typeof(string)),
    _scalar(nameof(PerspectiveMetadata.CommitSequence), nameof(PerspectiveMetadata.CommitSequence), typeof(long?)),
    _scalar(nameof(PerspectiveMetadata.LifeId), nameof(PerspectiveMetadata.LifeId), typeof(string)),
    _scalar(nameof(PerspectiveMetadata.EventsSinceSnapshot), nameof(PerspectiveMetadata.EventsSinceSnapshot), typeof(int?)),
  ];

  /// <summary>
  /// The column a member of <see cref="PerspectiveRow{TModel}"/> itself is stored in, or null for a member that is a
  /// document (data, scope, metadata) rather than a column.
  /// </summary>
  /// <param name="member">The member's name.</param>
  /// <returns>The column, or null.</returns>
  public static string? ColumnOf(string member) => member switch {
    "Id" => "id",
    "CreatedAt" => "created_at",
    "UpdatedAt" => "updated_at",
    "Version" => "version",
    _ => null,
  };
}
