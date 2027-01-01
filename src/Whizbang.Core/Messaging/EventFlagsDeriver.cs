// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using Whizbang.Core.Minting;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Derives a received message's persisted <see cref="EventFlags"/> for the transport receive path,
/// where the payload may be a <c>JsonElement</c> and runtime interface checks are blind. The catalog
/// (via <see cref="IEventMarkerResolver"/>, keyed by type name) is the authority; the typed checks
/// remain as the fallback for payloads the local catalog does not know.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public static class EventFlagsDeriver {
  /// <summary>
  /// The flags to persist for a received message. Name-first: when <paramref name="markerResolver"/>
  /// knows the type behind <paramref name="wireTypeName"/> (the assembly-qualified wire form; reduced
  /// here to the catalog's no-assembly <c>Ns.Outer+Nested</c> form), its compile-time stamp is
  /// returned — correct whether the payload is typed or a <c>JsonElement</c>. Otherwise falls back to
  /// the runtime checks, which only see typed payloads.
  /// </summary>
  public static EventFlags Derive(
      object? payload,
      string? wireTypeName,
      IEventMarkerResolver? markerResolver,
      IEphemeralModeResolver? ephemeralModeResolver) {
    if (markerResolver is not null && ToClrTypeName(wireTypeName) is { } clrTypeName) {
      var resolved = markerResolver.Resolve(clrTypeName);
      if (resolved is not null) {
        // #3013: a type a keyed perspective routes stream-wide is kept whole, whatever its compile-time stamp says.
        return Perspectives.KeyedReachCatalog.KeepsEveryEventNamed(clrTypeName)
          ? resolved.Value & ~(EventFlags.Superseding | EventFlags.Ephemeral)
          : resolved.Value;
      }
    }
    return FromPayload(payload, ephemeralModeResolver);
  }

  /// <summary>
  /// The flags a typed payload declares through its marker interfaces (composite, collective), its ephemeral mode and
  /// whether its type is terminal (<see cref="Lifecycle.TerminalEvents"/>): what a payload in hand says about itself.
  /// </summary>
  /// <param name="payload">The payload, possibly null.</param>
  /// <param name="ephemeralModeResolver">Resolves the ephemeral mode, when one is registered.</param>
  /// <returns>The payload's flags.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsDeriverTests.cs</tests>
  internal static EventFlags FromPayload(object? payload, IEphemeralModeResolver? ephemeralModeResolver) =>
    (payload is ICompositeEvent ? EventFlags.Composite : EventFlags.None)
    | (payload is ICollectiveEvent ? EventFlags.Collective : EventFlags.None)
    | EphemeralFlagDeriver.Derive(payload, ephemeralModeResolver)
    // WS-3 S4: [TerminalEvent], registered by the generated catalog, so no reflection is needed to read it.
    | (payload is not null && Lifecycle.TerminalEvents.IsTerminal(payload.GetType()) ? EventFlags.Terminal : EventFlags.None)
    // #1729: [Superseding], registered by the generated catalog the same way.
    | (payload is not null && Lifecycle.SupersedingEvents.IsSuperseding(payload.GetType())
      // #3013: a type a keyed perspective routes stream-wide is kept whole, so it is never stored superseding.
      && !Perspectives.KeyedReachCatalog.KeepsEveryEvent(payload.GetType()) ? EventFlags.Superseding : EventFlags.None);

  /// <summary>
  /// Reduces an assembly-qualified wire type name ("Ns.Outer+Nested, Asm, Version=…") to the
  /// catalog's no-assembly <c>ClrTypeName</c> form. Generic payload type names (containing
  /// <c>[[</c>) are not catalog-addressed — returns null so the caller uses the typed fallback.
  /// </summary>
  internal static string? ToClrTypeName(string? wireTypeName) {
    if (string.IsNullOrWhiteSpace(wireTypeName) ||
        wireTypeName.Contains("[[", StringComparison.Ordinal)) {
      return null;
    }
    var name = TypeNameFormatter.GetFullName(wireTypeName);
    return name.Length == 0 ? null : name;
  }
}
