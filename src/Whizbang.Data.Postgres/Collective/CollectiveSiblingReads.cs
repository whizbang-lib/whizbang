// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>Whether an apply's predicate reads a sibling model (#3028 addendum A.6). Declared for the tests; not built yet.</summary>
internal static class CollectiveSiblingReads {
  /// <summary>The refusal reason of an apply whose handler reads a sibling model while it builds its spec.</summary>
  public const string WHILE_BUILDING = "its handler reads a sibling model through ICollectiveQuery.Of<>() while it builds its spec";

  /// <summary>The refusal reason of an apply whose predicate reads a sibling model.</summary>
  public const string IN_PREDICATE = "its predicate reads a sibling model through ICollectiveQuery.Of<>()";

  /// <summary>Not built yet: finds nothing.</summary>
  /// <param name="entry">The handler's apply entry.</param>
  /// <param name="handler">The handler.</param>
  /// <param name="collective">The stored collective.</param>
  /// <returns>No spec and no reason.</returns>
  public static (object? Spec, string? Reason) Inspect(CollectiveApplyEntry entry, object handler, ICollectiveEvent collective) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(handler);
    ArgumentNullException.ThrowIfNull(collective);
    return (null, null);
  }
}
