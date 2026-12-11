// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>Whether a collective's setters write only immutable values (#3055). Not yet implemented.</summary>
internal static class CollectiveSetterValues {
  /// <summary>Whether a value of <paramref name="type"/> cannot be changed in place.</summary>
  internal static bool IsImmutable(Type type) {
    ArgumentNullException.ThrowIfNull(type);
    return false;
  }

  /// <summary>Whether every value <paramref name="setters"/> writes is of an immutable type.</summary>
  internal static bool AreImmutable<TModel>(Expression<Action<ICollectiveSetters<TModel>>> setters) where TModel : class {
    ArgumentNullException.ThrowIfNull(setters);
    return false;
  }
}
