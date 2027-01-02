// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Where an event's content is (#2435): the kind of its body locator, as <c>wh_event_body.locator_kind</c> stores it. Every
/// event keeps its envelope; the locator says what became of the body.
/// </summary>
/// <remarks>
/// The set grows: a later release adds kinds (a body stored as a difference from a base, a body in the archive store, a
/// body whose key was destroyed, a body shared by its content hash, an archived body released by thinning or by
/// retention), each with a number of its own, and the numbers 1, 2 and 4 to 7 are kept for them. A stored number this
/// release does not know is refused by <see cref="EventBodyResolver"/>, never read as <see cref="Inline"/>.
/// </remarks>
/// <docs>fundamentals/events/body-locator#kinds</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs</tests>
public enum EventBodyLocatorKind : short {
  /// <summary>The body is stored in its row. Stored as NULL: every row from before the locator, and every row stored whole.</summary>
  Inline = 0,

  /// <summary>
  /// The body was given up when a newer copy of the event's key was stored (<see cref="Lifecycle.SupersedeLayout.EnvelopeOnly"/>);
  /// the locator's target is that newer copy. A read returns a marker.
  /// </summary>
  Superseded = 3,
}

/// <summary>
/// The marker context of a read event (#2435): the event's own body is not stored, and the payload it carries is that of
/// another event. Set on <see cref="Observability.MessageEnvelope{TMessage}.BodyMarker"/> by every read; null on an event
/// read with its own body.
/// </summary>
/// <param name="Kind">Why the event has no body of its own.</param>
/// <param name="SourceEventId">The event whose body the envelope carries: for <see cref="EventBodyLocatorKind.Superseded"/>,
/// the newest copy of the key that is still stored whole.</param>
/// <param name="SourceEventType">That event's stored type name, which is the payload's type: in a superseding group it
/// may differ from the type the marker was stored as.</param>
/// <docs>fundamentals/events/body-locator#marker-replay</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs</tests>
public sealed record EventBodyMarker(EventBodyLocatorKind Kind, Guid SourceEventId, string SourceEventType);
