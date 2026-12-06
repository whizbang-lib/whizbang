// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// A stream read that observes cancellation only through the token its enumerator is given, as a query's async enumerable
/// does, and that cancels <paramref name="source"/> once its first event is read, as a caller cancelled mid-read (#2869).
/// </summary>
/// <param name="source">Cancelled after the first event any read of this instance yields.</param>
internal sealed class EnumeratorTokenOnlyRead(CancellationTokenSource source) {
  /// <summary>The events read after the source given to this instance was cancelled.</summary>
  public int ReadAfterCancellation { get; private set; }

  /// <summary>Reads <paramref name="events"/>, stopping only when the enumerator's token is cancelled.</summary>
  public async IAsyncEnumerable<MessageEnvelope<IEvent>> Of(
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    foreach (var envelope in events) {
      cancellationToken.ThrowIfCancellationRequested();
      if (source.IsCancellationRequested) {
        ReadAfterCancellation++;
      }
      yield return envelope;
      await source.CancelAsync();
    }
  }
}
