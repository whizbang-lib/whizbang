// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Derives the <see cref="EventFlags.Ephemeral"/> category flag for a payload at dispatch time — the
/// ephemeral analogue of the inline <c>payload is ICompositeEvent</c> / <c>ICollectiveEvent</c> checks.
/// Ephemeral is composable (the <c>[Ephemeral]</c> authority can sit on a base record or a marker interface,
/// not just <see cref="IEphemeralEvent"/>), so this consults the source-generated
/// <see cref="IEphemeralModeResolver"/> as well, and falls back to the shipped <see cref="IEphemeralEvent"/>
/// marker when no resolver is wired (some minimal test hosts). The resulting flag is persisted on
/// <c>wh_event_store.flags</c> and read by the emit chain (body offload) and the reaper.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
internal static class EphemeralFlagDeriver {
  /// <summary>
  /// <see cref="EventFlags.Ephemeral"/> when <paramref name="payload"/> is ephemeral (the
  /// <see cref="IEphemeralEvent"/> marker, or the <paramref name="resolver"/> recognises its runtime type),
  /// otherwise <see cref="EventFlags.None"/>. Null payload / null resolver are handled (safe default None).
  /// </summary>
  public static EventFlags Derive(object? payload, IEphemeralModeResolver? resolver) {
    if (payload is null) {
      return EventFlags.None;
    }
    // Compacted = permanent StateBased (E3): the carry-forward origin. Checked first so a compaction summary
    // is flagged Compacted (never reaped), not Ephemeral (self-destruct). It shares StateBased with ephemeral
    // for the replay guards, but the reaper keys on Ephemeral alone, so a Compacted origin is protected by mode.
    if (payload is ICompactedEvent) {
      return EventFlags.Compacted;
    }
    // #3013: a type a keyed perspective routes stream-wide is kept whole, so it is never stored ephemeral (reaped).
    if (Perspectives.KeyedReachCatalog.KeepsEveryEvent(payload.GetType())) {
      return EventFlags.None;
    }
    if (payload is IEphemeralEvent) {
      return EventFlags.Ephemeral;
    }
    return resolver?.IsEphemeral(payload.GetType()) == true
      ? EventFlags.Ephemeral
      : EventFlags.None;
  }
}
