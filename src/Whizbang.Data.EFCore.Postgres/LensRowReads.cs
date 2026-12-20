// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// What every lens read by id returns for the row it found: the row's model, or null when it found nothing. A read
/// reports what is committed, so a row whose creating write the open receptor handling still holds reads as missing,
/// which is what an existence check ("does it exist yet? if not, create it") needs.
/// </summary>
/// <docs>fundamentals/receptors/command-refusal#reading-what-the-receptor-wrote</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LensReadOfAHeldWriteTests.cs</tests>
internal static class LensRowReads {
  /// <summary>The model of <paramref name="row"/>; null when no row was found.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="row">The row the read found, or null.</param>
  /// <returns>The row's model, or null.</returns>
  internal static TModel? DataOf<TModel>(PerspectiveRow<TModel>? row) where TModel : class {
    // upstream-workaround: dotnet/efcore#38625
    return row is null ? null : PerspectiveDataCoalescer.CoalescedData(row); // WORKAROUND(dotnet/efcore#38625)
  }
}
