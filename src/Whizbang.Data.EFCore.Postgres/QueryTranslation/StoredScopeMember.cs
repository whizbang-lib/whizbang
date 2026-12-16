// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// A query marker that reads one member of a stored scope column as text, <c>scope -&gt;&gt; 't'</c>.
/// </summary>
/// <remarks>
/// <para>
/// The event store's scope column is read through a value converter, the source-generated serializer over the data
/// source's own options, so a row the Dapper driver, the SQL functions or an earlier release wrote reads exactly as it
/// always did (#3105). A converted column cannot be navigated in a query, so the filterable event store query reads a
/// member through this marker instead, translated by <see cref="JsonbContainmentTranslator"/>.
/// </para>
/// <para>
/// The keys are the scope's stored names (its <c>[JsonPropertyName]</c>s), pinned against the serializer by
/// <c>StoredScopeMemberTests</c>.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/event-store-query</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/StoredScopeMemberTests.cs</tests>
internal static class StoredScopeMember {
  /// <summary>The stored key of <see cref="PerspectiveScope.TenantId"/>.</summary>
  internal const string TENANT = "t";

  /// <summary>The stored key of <see cref="PerspectiveScope.UserId"/>.</summary>
  internal const string USER = "u";

  /// <summary>The stored key of <see cref="PerspectiveScope.OrganizationId"/>.</summary>
  internal const string ORGANIZATION = "o";

  /// <summary>The stored key of <see cref="PerspectiveScope.CustomerId"/>.</summary>
  internal const string CUSTOMER = "c";

  /// <summary>A member of a stored scope, as text; null when the scope or the member is absent.</summary>
  /// <param name="scope">The scope column.</param>
  /// <param name="key">The member's stored key.</param>
  /// <returns>Never returns; a query marker.</returns>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static string? Text(PerspectiveScope? scope, string key) =>
    throw new NotSupportedException("StoredScopeMember is a query marker and is only valid inside a LINQ query.");

  /// <summary>The <see cref="Text"/> marker.</summary>
  internal static readonly MethodInfo TextMethod = ((Func<PerspectiveScope?, string, string?>)Text).Method;

  /// <summary><c>scope -&gt;&gt; key</c>, typed as text by the key's own mapping.</summary>
  [SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
    Justification = "PgUnknownBinaryExpression is the provider's seam for an arbitrary operator, the same one the " +
      "containment translation relies on; ProviderCapabilities pins the provider versions this was validated against.")]
  internal static SqlExpression EmitText(IReadOnlyList<SqlExpression> args) =>
    new PgUnknownBinaryExpression(args[0], args[1], "->>", typeof(string), args[1].TypeMapping);
}
