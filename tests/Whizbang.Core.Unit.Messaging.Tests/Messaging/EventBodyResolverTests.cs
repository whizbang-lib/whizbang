// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The one resolver under every read of a stored event (#2435): an inline body is returned untouched without a look at
/// its locator, a Superseded locator is read as the newer copy's body with the marker context or passed over, and a
/// locator kind this release does not know is refused rather than read as inline.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/EventBodyResolver.cs</code-under-test>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
public class EventBodyResolverTests {
  private const string OLDER_TYPE = "MyApp.EmbeddingCreated, MyApp";
  private const string NEWER_TYPE = "MyApp.EmbeddingUpdated, MyApp";
  private const short SUPERSEDED = 3;

  [Test]
  public async Task Resolve_AnInlineBody_IsItsOwnBody_AndItsLocatorIsNotLookedAtAsync() {
    // A locator of a kind no release knows, on a row whose flag says inline: it must not be read, let alone refused.
    var stored = new StoredEventBody((Guid)TrackedGuid.New(), OLDER_TYPE, EventFlags.Superseding, "{\"n\":1}", LocatorKind: 99);

    var resolved = EventBodyResolver.Resolve(stored);

    await Assert.That(resolved).IsEqualTo(new ResolvedEventBody(EventBodyResolution.Inline, OLDER_TYPE, "{\"n\":1}", null));
    await Assert.That(resolved.IsReadable).IsTrue();
  }

  [Test]
  public async Task Resolve_AnInlineEventWithNoBody_IsUnresolvable_AsAReapedBodyIsAsync() {
    var stored = new StoredEventBody((Guid)TrackedGuid.New(), OLDER_TYPE, EventFlags.Ephemeral, null);

    var resolved = EventBodyResolver.Resolve(stored);

    await Assert.That(resolved.Resolution).IsEqualTo(EventBodyResolution.Unresolvable);
    await Assert.That(resolved.IsReadable).IsFalse();
    await Assert.That(resolved.Marker).IsNull();
  }

  [Test]
  public async Task Resolve_ASupersededLocator_IsTheNewerCopysBodyUnderItsType_WithTheMarkerContextAsync() {
    var newer = (Guid)TrackedGuid.New();
    var stored = _marker(source: newer);

    var resolved = EventBodyResolver.Resolve(stored);

    await Assert.That(resolved.Resolution).IsEqualTo(EventBodyResolution.Marker);
    await Assert.That(resolved.EventType).IsEqualTo(NEWER_TYPE).Because("the payload is the newer copy's, so its type is too");
    await Assert.That(resolved.Data).IsEqualTo("{\"n\":2}");
    await Assert.That(resolved.Marker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer, NEWER_TYPE));
    await Assert.That(resolved.IsReadable).IsTrue();
  }

  [Test]
  public async Task Resolve_AMarkerWhoseTypeDelivers_IsDelivered_AndOneWhoseTypeSkips_IsPassedOverAsync() {
    var stored = _marker(source: (Guid)TrackedGuid.New());
    var asked = new List<string>();

    var delivered = EventBodyResolver.Resolve(stored, type => { asked.Add(type); return MarkerReplay.Deliver; });
    var skipped = EventBodyResolver.Resolve(stored, _ => MarkerReplay.Skip);

    await Assert.That(delivered.Resolution).IsEqualTo(EventBodyResolution.Marker);
    await Assert.That(asked).IsEquivalentTo([OLDER_TYPE]).Because("the marker's own stored type decides, not the newer copy's");
    await Assert.That(skipped).IsEqualTo(new ResolvedEventBody(EventBodyResolution.Skipped, OLDER_TYPE, null, null));
    await Assert.That(skipped.IsReadable).IsFalse();
  }

  [Test]
  [Arguments(false, true, true)]
  [Arguments(true, false, true)]
  [Arguments(true, true, false)]
  public async Task Resolve_AMarkerWithNoCopyOfItsKeyStoredWhole_IsUnresolvableAsync(bool hasSource, bool hasType, bool hasData) {
    var stored = new StoredEventBody((Guid)TrackedGuid.New(), OLDER_TYPE, EventFlags.Superseding | EventFlags.BodyNotInline, null,
      SUPERSEDED, hasSource ? (Guid)TrackedGuid.New() : null, hasType ? NEWER_TYPE : null, hasData ? "{}" : null);

    var resolved = EventBodyResolver.Resolve(stored);

    await Assert.That(resolved).IsEqualTo(new ResolvedEventBody(EventBodyResolution.Unresolvable, OLDER_TYPE, null, null));
  }

  [Test]
  public async Task Resolve_TheFlagWithNoLocator_IsUnresolvableAsync() {
    var stored = new StoredEventBody((Guid)TrackedGuid.New(), OLDER_TYPE, EventFlags.BodyNotInline, null);

    await Assert.That(EventBodyResolver.Resolve(stored).Resolution).IsEqualTo(EventBodyResolution.Unresolvable);
  }

  [Test]
  public async Task Resolve_AKindThisReleaseDoesNotKnow_IsRefused_NamingTheEventAndTheKindAsync() {
    var eventId = (Guid)TrackedGuid.New();
    var stored = new StoredEventBody(eventId, OLDER_TYPE, EventFlags.BodyNotInline, null, LocatorKind: 2);

    var thrown = await Assert.That(() => EventBodyResolver.Resolve(stored)).Throws<UnknownEventBodyLocatorException>();

    await Assert.That(thrown!.EventId).IsEqualTo(eventId);
    await Assert.That(thrown.LocatorKind).IsEqualTo((short)2);
    await Assert.That(thrown.Message).Contains(eventId.ToString()).And.Contains("kind 2");
  }

  [Test]
  public async Task Resolve_RequiresWhatTheStoreHoldsAsync() {
    await Assert.That(() => EventBodyResolver.Resolve(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>The stored numbers never change: a row written by one release is read by the next.</summary>
  [Test]
  public async Task TheLocatorKinds_KeepTheirStoredNumbersAsync() {
    await Assert.That(Enum.GetValues<EventBodyLocatorKind>().Select(k => $"{k}={(short)k}"))
      .IsEquivalentTo(["Inline=0", "Superseded=3"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("wh_event_body.locator_kind holds 3 for a superseded body, and the reaper writes it");
  }

  private static StoredEventBody _marker(Guid source) => new(
    (Guid)TrackedGuid.New(), OLDER_TYPE, EventFlags.Superseding | EventFlags.BodyNotInline, null,
    SUPERSEDED, source, NEWER_TYPE, "{\"n\":2}");
}
