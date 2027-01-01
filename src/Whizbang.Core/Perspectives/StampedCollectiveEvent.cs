// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One recorded decision of a collective apply, as a replay folds it (#3028 I1): the apply of
/// <see cref="Collective"/> by the handler <see cref="EntryKey"/> names reached the row live, so the replay applies that
/// handler's setters at the stamp's anchor and evaluates no predicate. Its <see cref="Seq"/> is the stamp's order, which a
/// snapshot the replay takes records as its stamp mark.
/// </summary>
/// <remarks>
/// Built by a collective replay applier around the stored collective and handed to the runner among the events a replay
/// folds; never stored, sent or serialized. An applier that folds stamps returns it from its interleave and folds it in
/// <see cref="ICollectiveReplayApplier.ApplyInMemory"/>.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
// WHIZ110 asks for a pinned identity so a stored type survives renames. This type is never stored, sent or serialized.
#pragma warning disable WHIZ110
internal sealed class StampedCollectiveEvent : ICollectiveEvent {
#pragma warning restore WHIZ110
  /// <summary>Wraps one stamp of <paramref name="collective"/>.</summary>
  /// <param name="collective">The stored collective the apply ran.</param>
  /// <param name="entryKey">The apply's handler, as its <see cref="CollectiveApplyEntry.EntryKey"/>.</param>
  /// <param name="seq">The stamp's order.</param>
  public StampedCollectiveEvent(ICollectiveEvent collective, string entryKey, long seq) {
    ArgumentNullException.ThrowIfNull(collective);
    ArgumentException.ThrowIfNullOrWhiteSpace(entryKey);
    Collective = collective;
    EntryKey = entryKey;
    Seq = seq;
  }

  /// <summary>The stored collective the apply ran.</summary>
  public ICollectiveEvent Collective { get; }

  /// <summary>The handler whose apply reached the row.</summary>
  public string EntryKey { get; }

  /// <summary>The stamp's order.</summary>
  public long Seq { get; }

  /// <inheritdoc/>
  public CollectiveScope Scope => Collective.Scope;
}
