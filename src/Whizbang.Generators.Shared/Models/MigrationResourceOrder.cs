// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The order the generator emits migrations in: by the integer the file name starts with, then by the whole name.
/// </summary>
/// <remarks>
/// <para>
/// The generator's copy of the rule the Dapper driver runs migrations by (<c>Whizbang.Data.Postgres.MigrationFileOrder</c>),
/// kept separate because a generator runs as an analyzer and cannot reference that assembly at build time.
/// <c>MigrationFileOrderParityTests</c> fails when the two disagree on any pair of names.
/// </para>
/// <para>
/// Ordering by the name as text puts <c>1006_</c> between <c>099_</c> and <c>100_</c>. A resource name is ordered after
/// its prefix is removed; a path is ordered by its file name.
/// </para>
/// </remarks>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
/// <tests>tests/Whizbang.Generators.Tests/MigrationResourceOrderTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/MigrationFileOrderParityTests.cs</tests>
public sealed class MigrationResourceOrder : IComparer<string> {
  /// <summary>The one instance; the comparer holds no state.</summary>
  public static MigrationResourceOrder Instance { get; } = new MigrationResourceOrder();

  private MigrationResourceOrder() { }

  /// <inheritdoc />
  public int Compare(string? x, string? y) {
    if (x is null || y is null) {
      return string.CompareOrdinal(x, y);
    }
    var (xStart, xLength) = _number(x);
    var (yStart, yLength) = _number(y);
    if (xLength > 0 && yLength > 0) {
      // Equal lengths once the leading zeros are gone compare as text; otherwise the longer is the larger number.
      var byNumber = xLength != yLength
        ? xLength.CompareTo(yLength)
        : string.CompareOrdinal(x, xStart, y, yStart, xLength);
      if (byNumber != 0) {
        return byNumber;
      }
    }
    return string.CompareOrdinal(x, y);
  }

  // The significant digits the file name starts with: where they begin and how many there are, leading zeros skipped.
  // A number of zeros alone has one significant digit, so "000" and "0" are the same number.
  private static (int Start, int Length) _number(string name) {
    var start = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1;
    var end = start;
    while (end < name.Length && (uint)(name[end] - '0') <= 9) {
      end++;
    }
    while (start < end - 1 && name[start] == '0') {
      start++;
    }
    return (start, end - start);
  }
}
