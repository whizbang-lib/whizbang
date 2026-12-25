// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Maps a perspective row's scope column: one converted jsonb value, on every build and every EF Core line.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why one converted value.</strong> upstream-workaround: dotnet/efcore#40026
/// (https://github.com/dotnet/efcore/issues/40026). Before EF Core 12, a native AOT executable cannot read an entity that
/// holds a JSON complex collection ("Model building is not supported", <c>RuntimeComplexProperty.GetCollectionAccessor</c>),
/// and the scope's <see cref="PerspectiveScope.Extensions"/> is one. Mapped as a complex property, no perspective row
/// could be read natively; mapped as one converted value (<see cref="PerspectiveScopeStorage"/>), the read never meets a
/// complex collection (#3297).
/// </para>
/// <para>
/// <strong>Why the same on every build.</strong> The owner's rule: one storage shape and one query shape whether or not
/// an application is published native AOT, so a service that moves between a JIT and a native build never needs a data
/// change, and the JIT tests exercise the model a native executable runs (a compiled model is generated from the JIT
/// model). There is deliberately no switch by build or by EF Core line.
/// </para>
/// <para>
/// <strong>What to re-evaluate when EF Core ships the fix</strong> (EF Core 12, on every line the library supports):
/// whether to map the scope as a complex property again. The stored document is already identical either way (the
/// converter writes every key the complex mapping wrote), so going back is a mapping change, not a data change; what it
/// would buy is Entity Framework's own translation of the scope's collections, which
/// <c>ConvertedScopeQueryRewriter</c> and the two scope table functions provide today. Until then, remove nothing.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveScopeMappingTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PerspectiveScopeMapping {
  /// <summary>Maps the row's scope column as one converted jsonb value.</summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="entity">The row's entity builder.</param>
  public static void Map<TModel>(EntityTypeBuilder<PerspectiveRow<TModel>> entity) where TModel : class {
    ArgumentNullException.ThrowIfNull(entity);

    // upstream-workaround: dotnet/efcore#40026. One converted value: a native read never meets a complex collection.
    entity.Property(e => e.Scope).HasColumnName(COLUMN).HasColumnType("jsonb")
      .HasConversion(PerspectiveScopeStorage.Converter(), PerspectiveScopeStorage.Comparer())
      .UsePropertyAccessMode(PropertyAccessMode.Property);
  }

  private const string COLUMN = "scope";
}
