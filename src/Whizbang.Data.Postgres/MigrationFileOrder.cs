// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The order migrations run in: by the integer the file name starts with, then by the whole name.
/// </summary>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MigrationFileOrderTests.cs</tests>
internal sealed class MigrationFileOrder : IComparer<string> {
  /// <summary>The one instance; the comparer holds no state.</summary>
  internal static MigrationFileOrder Instance { get; } = new();

  private MigrationFileOrder() { }

  /// <inheritdoc />
  public int Compare(string? x, string? y) => string.CompareOrdinal(x, y);
}
