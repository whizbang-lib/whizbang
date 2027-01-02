// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lifecycle;

namespace Whizbang.Core.Messaging;

/// <summary>
/// What a store holds for one event's body (#2435), as a read hands it to <see cref="EventBodyResolver"/>: the event's own
/// row, its locator, and, when the locator points at another event, what that event holds.
/// </summary>
/// <param name="EventId">The event.</param>
/// <param name="EventType">The type name the event is stored under.</param>
/// <param name="Flags">The event's stored flags; <see cref="EventFlags.BodyNotInline"/> says the locator must be read.</param>
/// <param name="Data">The event's own stored body, or null when it holds none.</param>
/// <param name="LocatorKind">The stored locator kind as its number, or null for an inline body.</param>
/// <param name="SourceEventId">The event the body is read from, or null when the locator names none that is stored whole.</param>
/// <param name="SourceEventType">That event's stored type name.</param>
/// <param name="SourceData">That event's stored body.</param>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs</tests>
public sealed record StoredEventBody(
  Guid EventId, string EventType, EventFlags Flags, string? Data,
  short? LocatorKind = null, Guid? SourceEventId = null, string? SourceEventType = null, string? SourceData = null);

/// <summary>How <see cref="EventBodyResolver"/> resolved an event's body.</summary>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
public enum EventBodyResolution {
  /// <summary>The event's own body.</summary>
  Inline,

  /// <summary>Another event's body, read at this event's position: <see cref="ResolvedEventBody.Marker"/> names it.</summary>
  Marker,

  /// <summary>A marker its type passes over (<see cref="MarkerReplay.Skip"/>): the read returns nothing at its position.</summary>
  Skipped,

  /// <summary>
  /// No body can be read: the event holds none and its locator names no event that is stored whole (its target was
  /// removed by a cut, or the locator row itself is gone). The read returns nothing at its position, as for a body a
  /// reap deleted.
  /// </summary>
  Unresolvable,
}

/// <summary>An event's body as a read returns it.</summary>
/// <param name="Resolution">How it was resolved.</param>
/// <param name="EventType">The type name of <paramref name="Data"/>: the event's own, or the marker's source event's.</param>
/// <param name="Data">The body, or null when the read returns nothing for the event.</param>
/// <param name="Marker">The marker context, when the body is another event's.</param>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
public sealed record ResolvedEventBody(EventBodyResolution Resolution, string EventType, string? Data, EventBodyMarker? Marker) {
  /// <summary>Whether the read returns the event: it has a body, its own or a marker's.</summary>
  public bool IsReadable => Data is not null;
}

/// <summary>
/// The one resolver under every read of a stored event (#2435): it turns what the store holds for an event's body into
/// what the read returns. The event store reads, the perspective drain, replay, rewind, rebuild, the collective applier,
/// integrity answers and redelivery all hand their rows to it, so none of them needs to know where a body is stored.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description><b>Inline</b> (no <see cref="EventFlags.BodyNotInline"/>): the event's own body, untouched. The
///   locator is not looked at, so the common read pays nothing.</description></item>
///   <item><description><b>Superseded</b>: the body of the newer copy the store found for it, under that copy's type
///   name, with the marker context; or nothing when the marker's type is set to <see cref="MarkerReplay.Skip"/>, or when
///   no copy of its key is stored whole any more.</description></item>
///   <item><description><b>A kind this release does not know</b>: refused with an
///   <see cref="UnknownEventBodyLocatorException"/> naming the event and the kind. It is never read as inline: a newer
///   release wrote it, and reading past it would return an event with no content as if it had some.</description></item>
/// </list>
/// </remarks>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs</tests>
public static class EventBodyResolver {
  /// <summary>Resolves <paramref name="stored"/>.</summary>
  /// <param name="stored">What the store holds for the event's body.</param>
  /// <param name="markerReplay">What a read does with a marker of the given stored type name; null delivers every marker.</param>
  /// <returns>The body as the read returns it.</returns>
  /// <exception cref="UnknownEventBodyLocatorException">The event's locator is of a kind this release does not know.</exception>
  public static ResolvedEventBody Resolve(StoredEventBody stored, Func<string, MarkerReplay>? markerReplay = null) {
    ArgumentNullException.ThrowIfNull(stored);
    if ((stored.Flags & EventFlags.BodyNotInline) == 0) {
      return stored.Data is null
        ? new ResolvedEventBody(EventBodyResolution.Unresolvable, stored.EventType, null, null)
        : new ResolvedEventBody(EventBodyResolution.Inline, stored.EventType, stored.Data, null);
    }
    return stored.LocatorKind switch {
      (short)EventBodyLocatorKind.Superseded => _superseded(stored, markerReplay),
      // The flag without a locator: the body row is gone (an archive and restore carries no locator yet).
      null => new ResolvedEventBody(EventBodyResolution.Unresolvable, stored.EventType, null, null),
      _ => throw UnknownEventBodyLocatorException.For(stored.EventId, stored.LocatorKind.Value),
    };
  }

  private static ResolvedEventBody _superseded(StoredEventBody stored, Func<string, MarkerReplay>? markerReplay) {
    if (markerReplay?.Invoke(stored.EventType) == MarkerReplay.Skip) {
      return new ResolvedEventBody(EventBodyResolution.Skipped, stored.EventType, null, null);
    }
    if (stored.SourceEventId is not { } source || stored.SourceData is null || stored.SourceEventType is null) {
      return new ResolvedEventBody(EventBodyResolution.Unresolvable, stored.EventType, null, null);
    }
    return new ResolvedEventBody(EventBodyResolution.Marker, stored.SourceEventType, stored.SourceData,
      new EventBodyMarker(EventBodyLocatorKind.Superseded, source, stored.SourceEventType));
  }
}

/// <summary>
/// A stored event's body locator is of a kind this release does not know (#2435): a newer release of the framework wrote
/// it. The read stops rather than return the event without its content; run the release that wrote it.
/// </summary>
/// <docs>operations/diagnostics/error-reference#unknown-event-body-locator</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs:Resolve_AKindThisReleaseDoesNotKnow_IsRefused_NamingTheEventAndTheKindAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "The exception is only meaningful with the event and the locator kind it could not read; the standard constructors would produce one without them.")]
public sealed class UnknownEventBodyLocatorException(
  string message, Guid eventId, short locatorKind, Exception? innerException = null)
    : InvalidOperationException(message, innerException) {

  /// <summary>The event whose body could not be read.</summary>
  public Guid EventId { get; } = eventId;

  /// <summary>The stored locator kind.</summary>
  public short LocatorKind { get; } = locatorKind;

  /// <summary>The exception for an event whose stored locator kind this release does not know.</summary>
  /// <param name="eventId">The event.</param>
  /// <param name="locatorKind">The stored kind.</param>
  /// <returns>The exception, naming both and what to do.</returns>
  public static UnknownEventBodyLocatorException For(Guid eventId, short locatorKind) => new(
    $"Event {eventId} has a body locator of kind {locatorKind}, which this release of Whizbang does not know. "
    + "A newer release wrote it; its content cannot be read here. Run the release that wrote it "
    + "(see the error reference, 'Unknown event body locator').", eventId, locatorKind);
}
