// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>One extension of a perspective row's scope, as the extensions table function returns it.</summary>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PerspectiveScopeExtensionRow {
  /// <summary>The extension's key (<c>k</c>).</summary>
  public string Key { get; set; } = string.Empty;

  /// <summary>The extension's value (<c>v</c>).</summary>
  public string? Value { get; set; }

  /// <summary>The extension's position in the scope's array, from 1: the row's key and its order.</summary>
  public long Ordinal { get; set; }
}

/// <summary>One allowed principal of a perspective row's scope, as the principals table function returns it.</summary>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PerspectiveScopePrincipalRow {
  /// <summary>The principal.</summary>
  public string Value { get; set; } = string.Empty;

  /// <summary>The principal's position in the scope's array, from 1: the row's key and its order.</summary>
  public long Ordinal { get; set; }
}

/// <summary>
/// The table functions a perspective row's converted scope is queried through (#3297), and their mapping.
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). The scope is one converted
/// value (<see cref="PerspectiveScopeMapping"/>), which Entity Framework cannot navigate, so a query over its extensions
/// or allowed principals is rewritten to read <c>wh_scope_extensions(scope)</c> and
/// <c>wh_scope_allowed_principals(scope)</c> (migration 1660) as table functions, ordered by position. Any predicate,
/// projection or element operator the complex mapping translated over the collections translates over these, with the
/// same rows. The rewrite is <c>ConvertedScopeQueryRewriter</c>; shapes a GIN index can answer keep their own operators.
/// </para>
/// <para>
/// Mapped with <c>HasDbFunction</c> and no custom translation, so a compiled model carries it (#3105); the row types
/// map to no table, so no schema operation creates one.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveScopeMappingTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PerspectiveScopeTables {
  private const string MARKER_ONLY = "PerspectiveScopeTables is a table function and is only valid inside a LINQ query.";

  /// <summary>The scope's extensions, one row per element: <c>wh_scope_extensions(scope)</c>.</summary>
  /// <param name="scope">The scope column, as jsonb.</param>
  /// <returns>Never returns; a table function.</returns>
  public static IQueryable<PerspectiveScopeExtensionRow> Extensions(string scope) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>The scope's allowed principals, one row per element: <c>wh_scope_allowed_principals(scope)</c>.</summary>
  /// <param name="scope">The scope column, as jsonb.</param>
  /// <returns>Never returns; a table function.</returns>
  public static IQueryable<PerspectiveScopePrincipalRow> AllowedPrincipals(string scope) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>The <see cref="Extensions"/> function.</summary>
  public static readonly MethodInfo ExtensionsMethod = ((Func<string, IQueryable<PerspectiveScopeExtensionRow>>)Extensions).Method;

  /// <summary>The <see cref="AllowedPrincipals"/> function.</summary>
  public static readonly MethodInfo AllowedPrincipalsMethod = ((Func<string, IQueryable<PerspectiveScopePrincipalRow>>)AllowedPrincipals).Method;

  /// <summary>Maps the two functions and their row types on a model.</summary>
  /// <param name="modelBuilder">The model being configured.</param>
  public static void Map(ModelBuilder modelBuilder) {
    ArgumentNullException.ThrowIfNull(modelBuilder);

    // upstream-workaround: dotnet/efcore#40026. The table functions of the converted scope (#3297).
    modelBuilder.HasDbFunction(ExtensionsMethod).HasName("wh_scope_extensions")
      .HasParameter("scope", p => p.HasStoreType("jsonb"));
    modelBuilder.HasDbFunction(AllowedPrincipalsMethod).HasName("wh_scope_allowed_principals")
      .HasParameter("scope", p => p.HasStoreType("jsonb"));

    modelBuilder.Entity<PerspectiveScopeExtensionRow>(entity => {
      entity.ToTable("wh_scope_extension_rows", t => t.ExcludeFromMigrations());
      entity.HasKey(e => e.Ordinal);
      entity.Property(e => e.Key).HasColumnName("k");
      entity.Property(e => e.Value).HasColumnName("v");
      entity.Property(e => e.Ordinal).HasColumnName("ord");
    });
    modelBuilder.Entity<PerspectiveScopePrincipalRow>(entity => {
      entity.ToTable("wh_scope_principal_rows", t => t.ExcludeFromMigrations());
      entity.HasKey(e => e.Ordinal);
      entity.Property(e => e.Value).HasColumnName("value");
      entity.Property(e => e.Ordinal).HasColumnName("ord");
    });
  }

  /// <summary>An extension row as the scope holds it.</summary>
  internal static readonly Expression<Func<PerspectiveScopeExtensionRow, ScopeExtension>> AsExtension =
    row => new ScopeExtension { Key = row.Key, Value = row.Value };

  /// <summary>An extension row's position.</summary>
  internal static readonly Expression<Func<PerspectiveScopeExtensionRow, long>> ExtensionOrdinal = row => row.Ordinal;

  /// <summary>A principal row's value.</summary>
  internal static readonly Expression<Func<PerspectiveScopePrincipalRow, string>> AsPrincipal = row => row.Value;

  /// <summary>A principal row's position.</summary>
  internal static readonly Expression<Func<PerspectiveScopePrincipalRow, long>> PrincipalOrdinal = row => row.Ordinal;

  /// <summary><c>Queryable.OrderBy</c> over extension rows by position.</summary>
  internal static readonly MethodInfo OrderExtensionsMethod =
    ((Func<IQueryable<PerspectiveScopeExtensionRow>, Expression<Func<PerspectiveScopeExtensionRow, long>>, IOrderedQueryable<PerspectiveScopeExtensionRow>>)Queryable.OrderBy).Method;

  /// <summary><c>Queryable.Select</c> from extension rows to extensions.</summary>
  internal static readonly MethodInfo SelectExtensionsMethod =
    ((Func<IQueryable<PerspectiveScopeExtensionRow>, Expression<Func<PerspectiveScopeExtensionRow, ScopeExtension>>, IQueryable<ScopeExtension>>)Queryable.Select).Method;

  /// <summary><c>Queryable.OrderBy</c> over principal rows by position.</summary>
  internal static readonly MethodInfo OrderPrincipalsMethod =
    ((Func<IQueryable<PerspectiveScopePrincipalRow>, Expression<Func<PerspectiveScopePrincipalRow, long>>, IOrderedQueryable<PerspectiveScopePrincipalRow>>)Queryable.OrderBy).Method;

  /// <summary><c>Queryable.Select</c> from principal rows to principals.</summary>
  internal static readonly MethodInfo SelectPrincipalsMethod =
    ((Func<IQueryable<PerspectiveScopePrincipalRow>, Expression<Func<PerspectiveScopePrincipalRow, string>>, IQueryable<string>>)Queryable.Select).Method;
}
