// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// What every lens read by id returns for the row it found (#2783): the row's model, or, when it found nothing, null,
/// unless the open receptor handling still holds the write that creates the row, which throws instead of letting the
/// caller wait for a row that cannot exist until the handling returns.
/// </summary>
/// <docs>fundamentals/receptors/command-refusal#reading-what-the-receptor-wrote</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LensReadOfAHeldWriteTests.cs</tests>
internal static class LensRowReads {
  /// <summary>The model of <paramref name="row"/>, read by <paramref name="id"/>; null when no row was found.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="row">The row the read found, or null.</param>
  /// <param name="id">The id the read looked for.</param>
  /// <returns>The row's model, or null.</returns>
  /// <exception cref="InvalidOperationException">No row was found and the open handling holds a write on stream <paramref name="id"/>.</exception>
  internal static TModel? DataOf<TModel>(PerspectiveRow<TModel>? row, Guid id) where TModel : class {
    if (row is null) {
      DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(id, typeof(TModel));
      return null;
    }
    return PerspectiveDataCoalescer.CoalescedData(row); // WORKAROUND(dotnet/efcore#38625)
  }
}
