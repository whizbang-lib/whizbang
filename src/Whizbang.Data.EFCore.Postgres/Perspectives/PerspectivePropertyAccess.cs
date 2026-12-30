// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Has Entity Framework use the property, never the backing field, of named members inside a perspective document. The
/// generated configuration calls it with each collection the model declares with a setter (#3176).
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40023. Reached through its backing field, a <c>List&lt;T&gt;</c> gets a by-value
/// field accessor from EF Core's query precompiler, and the first read in a native AOT executable throws
/// <c>BadImageFormatException</c>. Reached through its property, no accessor is declared. When EF Core ships the fix,
/// this class and the generated calls to it go.
/// </para>
/// <para>
/// The generator decides which members, from the model's symbols, because whether a setter is init-only is a fact of
/// the source; this class only finds each one in the model Entity Framework built, by name, so it never has to decide
/// whether a member is a primitive collection, a complex collection or a converted value. Per member, never for the
/// whole type: an init-only member set to property access is assigned in precompiled code that does not compile.
/// </para>
/// <para>
/// A path the model does not map is passed over, deliberately: a member Entity Framework does not map has no accessor
/// at all, so there is nothing to mask (a member the configuration ignores, such as a field promoted to a jsonb column).
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.CompiledModel.Tests/PerspectivePropertyAccessTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PerspectivePropertyAccess {
  /// <summary>
  /// Sets <see cref="PropertyAccessMode.Property"/> on each member the paths name, inside the complex property's type.
  /// </summary>
  /// <param name="complexProperty">The document's builder (the row's <c>Data</c>, or its <c>Scope</c>).</param>
  /// <param name="paths">Member paths, dot-separated, relative to the document; a collection's element members are
  /// named through the collection (<c>Items.Notes</c>).</param>
  public static void UseProperties(ComplexPropertyBuilder complexProperty, params string[] paths) {
    ArgumentNullException.ThrowIfNull(complexProperty);
    ArgumentNullException.ThrowIfNull(paths);
    foreach (var path in paths) {
      _find(complexProperty.Metadata.ComplexType, path)?.SetPropertyAccessMode(PropertyAccessMode.Property);
    }
  }

  /// <summary>The member a path names, or null when the model does not map it.</summary>
  private static IMutablePropertyBase? _find(IMutableTypeBase type, string path) {
    var segments = path.Split('.');
    var current = type;
    for (var i = 0; i < segments.Length - 1; i++) {
      var step = current.FindComplexProperty(segments[i]);
      if (step is null) {
        return null;
      }
      current = step.ComplexType;
    }

    var last = segments[^1];
    return (IMutablePropertyBase?)current.FindProperty(last) ?? current.FindComplexProperty(last);
  }
}
