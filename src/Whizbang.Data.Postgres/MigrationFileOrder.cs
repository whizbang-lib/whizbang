// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The order migrations run in: by the integer the file name starts with, then by the whole name.
/// </summary>
/// <remarks>
/// <para>
/// Ordering by the name as text was correct only while every number had three digits: it puts <c>1006_</c> between
/// <c>099_</c> and <c>100_</c>. Every shipped number is zero-padded to three digits, so for them the two orders are
/// the same and no database sees an existing migration move. Names that share a number (<c>040</c>, <c>042</c>,
/// <c>044</c> and a few later ones) keep their name order, as they always ran.
/// </para>
/// <para>
/// A path is ordered by its file name, so a test can order the files of a directory with this directly; a resource
/// name is ordered after its prefix is removed. A name with no leading digits compares by name against the rest,
/// which places it consistently before or after every numbered name. The EF Core generator orders with a copy of this
/// rule (<c>Whizbang.Generators.Shared.Models.MigrationResourceOrder</c>), because it runs as an analyzer and cannot
/// reference this assembly; <c>MigrationFileOrderParityTests</c> fails when the two disagree, and
/// <c>MigrationOrderSourceGuardTests</c> fails when a list of migrations is ordered any other way.
/// </para>
/// </remarks>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MigrationFileOrderTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/MigrationFileOrderParityTests.cs</tests>
internal sealed class MigrationFileOrder : IComparer<string> {
  /// <summary>The one instance; the comparer holds no state.</summary>
  internal static MigrationFileOrder Instance { get; } = new();

  private MigrationFileOrder() { }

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
