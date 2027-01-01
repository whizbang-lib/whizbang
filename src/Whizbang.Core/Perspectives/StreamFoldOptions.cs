// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// How a fold on read is asked for (#2674): the caller's scope the folded model must pass, or none for a read across
/// scopes.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldScopeTests.cs</tests>
public sealed record StreamFoldOptions {
  /// <summary>A read across scopes: the model is returned whatever scope it has.</summary>
  public static StreamFoldOptions Unscoped { get; } = new();

  /// <summary>
  /// The caller's scope, as the lens's default scope builds it: the folded model is returned only when the scope its row
  /// has after the folded events passes it, otherwise the read answers null, as a lens read of another scope's row does.
  /// Null reads across scopes.
  /// </summary>
  public ScopeFilterInfo? Scope { get; init; }

  /// <summary>
  /// Whether the fold reads the stream's version before anything else (#2659): the version the caller's unit of work
  /// carries to its append, so the append is refused when the stream moved since. False reads no version.
  /// </summary>
  /// <docs>fundamentals/event-store/optimistic-concurrency</docs>
  public bool ReadsStreamVersion { get; init; }
}
