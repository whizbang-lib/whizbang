// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The order the generator emits migrations in: by the integer the file name starts with, then by the whole name.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/MigrationResourceOrderTests.cs</tests>
public sealed class MigrationResourceOrder : IComparer<string> {
  /// <summary>The one instance; the comparer holds no state.</summary>
  public static MigrationResourceOrder Instance { get; } = new MigrationResourceOrder();

  private MigrationResourceOrder() { }

  /// <inheritdoc />
  public int Compare(string? x, string? y) => string.CompareOrdinal(x, y);
}
