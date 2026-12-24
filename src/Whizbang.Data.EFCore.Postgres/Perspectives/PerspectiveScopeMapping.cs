// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Maps a perspective row's scope column, the way the EF Core line the build runs against can read it under native
/// AOT.
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). The generated
/// configuration calls this for every perspective row (#3297). On a line that cannot read a JSON complex collection
/// natively (<see cref="IEntityFrameworkCoreLine.ReadsJsonComplexCollectionsNatively"/>, false on EF Core 10 and 11)
/// the scope is mapped as one converted jsonb value (<see cref="PerspectiveScopeStorage"/>), the way a polymorphic row
/// always stored it; otherwise as the complex property it was before, so a line that ships the fix goes back to it by
/// changing that one flag. Remove the converted branch, and this indirection, once every supported line reads complex
/// collections natively.
/// </para>
/// <para>
/// Applied on every build, not only a native one: a compiled model is generated from the model the JIT builds, so a
/// native-only mapping would leave the JIT tests exercising a model no native executable runs.
/// </para>
/// <para>
/// What the converted scope gives up is stated on the docs page and in ai-docs/efcore-aot-support.md; the query passes
/// that keep the scope's queries translating are in <c>ConvertedScopeQueryRewriter</c>.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveScopeMappingTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PerspectiveScopeMapping {
  /// <summary>Maps the row's scope column for the line the build runs against.</summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="entity">The row's entity builder.</param>
  public static void Map<TModel>(EntityTypeBuilder<PerspectiveRow<TModel>> entity) where TModel : class =>
    Map(entity, EntityFrameworkCoreLine.Current);

  /// <summary>Maps the row's scope column for <paramref name="line"/>.</summary>
  internal static void Map<TModel>(EntityTypeBuilder<PerspectiveRow<TModel>> entity, IEntityFrameworkCoreLine line)
      where TModel : class {
    ArgumentNullException.ThrowIfNull(entity);

    if (line.ReadsJsonComplexCollectionsNatively) {
      entity.ComplexProperty(e => e.Scope, s => {
        s.ToJson(COLUMN);
        s.UsePropertyAccessMode(PropertyAccessMode.Property);
        s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        PerspectivePropertyAccess.UseProperties(s, nameof(PerspectiveScope.AllowedPrincipals), nameof(PerspectiveScope.Extensions));
      });
      return;
    }

    // upstream-workaround: dotnet/efcore#40026. One converted value: the native read never meets a complex collection.
    entity.Property(e => e.Scope).HasColumnName(COLUMN).HasColumnType("jsonb")
      .HasConversion(PerspectiveScopeStorage.Converter(), PerspectiveScopeStorage.Comparer())
      .UsePropertyAccessMode(PropertyAccessMode.Property);
  }

  private const string COLUMN = "scope";
}
