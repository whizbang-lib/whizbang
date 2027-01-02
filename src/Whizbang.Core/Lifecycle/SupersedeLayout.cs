// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// What happens to the older copy of a <see cref="Attributes.SupersedingAttribute">superseding</see> event when a newer
/// copy of its key is stored (#2435). Declared on the type (<see cref="Attributes.SupersedingAttribute.Layout"/>) or in
/// configuration (<c>Whizbang:EventStore:Superseding:Types:&lt;Type&gt;:Layout</c>, which wins), and resolved once at
/// startup, where the startup report names the layout of every superseding type.
/// </summary>
/// <remarks>
/// <para>
/// Every layout folds to the same integrity digest: the digest counts a key once, by the oldest copy a service holds,
/// whether the older copy's row is kept, replaced or removed. Two services may therefore choose different layouts for
/// the same type and still compare equal.
/// </para>
/// <para>
/// This release builds <see cref="EnvelopeOnly"/> and <see cref="RemoveOlder"/>. <see cref="Default"/> keeps every copy
/// whole until the layouts it resolves to (<see cref="Layered"/>, <see cref="Archive"/>) are built, so nothing a later
/// default would have kept is given up now. Naming a layout that is not built yet fails the start, naming the setting.
/// </para>
/// <para>
/// The numbers are stored (<c>wh_supersede_layouts.layout</c>) and never change.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/SupersedeLayoutsTests.cs</tests>
public enum SupersedeLayout {
  /// <summary>
  /// The framework's choice: <see cref="Archive"/> when an archive store is registered, <see cref="Layered"/> otherwise.
  /// Neither is built in this release, so a type on the default keeps every copy whole, and its older copies stay queued
  /// for the layout it is given later. Nothing is removed.
  /// </summary>
  Default = 0,

  /// <summary>
  /// The older copy's body moves to the archive store and its envelope stays, so a read returns the original value from
  /// the archive. Not built in this release: naming it fails the start.
  /// </summary>
  Archive = 1,

  /// <summary>
  /// The older copy stays whole and becomes the base; the newer copy stores only its difference from it. Not built in
  /// this release: naming it fails the start.
  /// </summary>
  Layered = 2,

  /// <summary>
  /// The older copy keeps its envelope (its id, version, time, metadata and position in the stream) and gives up its
  /// body, which becomes a marker pointing at the newer copy. A read of it returns the newer copy's value with the
  /// marker context set (<see cref="Observability.MessageEnvelope{TMessage}.BodyMarker"/>). The stream keeps every
  /// position; the older value itself is gone.
  /// </summary>
  EnvelopeOnly = 3,

  /// <summary>
  /// The older copy's body is replaced by the newer body and the newer copy's row is removed, so the newer value appears
  /// early in the stream. Rewrites history; an explicit opt-in only. Not built in this release: naming it fails the start.
  /// </summary>
  ReplaceInPlace = 4,

  /// <summary>
  /// The older copy is removed, row and body, which leaves a hole in the stream where it was: what every superseding
  /// type did before layouts existed. Rewrites history; an explicit opt-in only, never a default.
  /// </summary>
  RemoveOlder = 5,
}

/// <summary>
/// What a read does with a marker: an event whose body was given up and now points at the newer copy of its key
/// (<see cref="SupersedeLayout.EnvelopeOnly"/>, #2435). Set per type in configuration
/// (<c>Whizbang:EventStore:Superseding:Types:&lt;Type&gt;:MarkerReplay</c>).
/// </summary>
/// <docs>fundamentals/events/body-locator#marker-replay</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventBodyResolverTests.cs</tests>
public enum MarkerReplay {
  /// <summary>
  /// The marker is read as the event it points at, at the marker's own position, with
  /// <see cref="Observability.MessageEnvelope{TMessage}.BodyMarker"/> set. A superseding type is latest-wins, so applying
  /// the newer value at the older position and again at its own gives the same model. The default.
  /// </summary>
  Deliver = 0,

  /// <summary>The marker is passed over: a read returns the events around it and nothing at its position.</summary>
  Skip = 1,
}
