// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Addressing;

/// <summary>
/// The integrity capability a service announces in its addressed-delivery hello and in each reply to one (#3067): what its
/// integrity answers can do, as a level, negotiated as <see cref="AddressedDeliveryProtocol"/> negotiates its versions. A
/// receiver records the latest level each sender announced, clamped to the highest level it knows, and a message without
/// one (an older release) reads as <see cref="NONE"/>. The announcement travels only on startup and on maintainer
/// assignment, so it adds no periodic traffic.
/// </summary>
/// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:IntegrityCapability_Negotiate_ClampsToWhatThisReleaseKnowsAsync</tests>
public static class IntegrityCapability {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>Nothing announced: an older release, or a driver that answers no integrity asks.</summary>
  public const int NONE = 0;

  /// <summary>
  /// The service names, on request, the id it holds a composite child under at a position a consumer holds the child at
  /// under its own legacy id (#2991). A consumer asks such an origin for its placed children's ids (migrations 1305, 1308).
  /// </summary>
  public const int NAMES_COMPOSITE_CHILD_IDS = 1;

  /// <summary>
  /// #3264: the service also sets aside, in that correspondence, a legacy child the consumer holds beside the service's own
  /// positioned copy of the same child (a twin, #3242), so the twin's siblings can be placed. An answer below this level
  /// about such a sibling says only that the service could not try: the consumer does not count it toward the unknown-answer
  /// bound, and asks the composite again at once when the service first answers at this level.
  /// </summary>
  /// <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:IntegrityCapability_KnowsTheLevelThatSetsALegacyTwinAside_AboveTheOneThatNamesIdsAsync</tests>
  public const int SETS_ASIDE_LEGACY_TWINS = 2;

  /// <summary>The highest level this release knows.</summary>
  public const int MAX = SETS_ASIDE_LEGACY_TWINS;
#pragma warning restore CA1707

  /// <summary>The level a sender announced, as this release reads it: never below <see cref="NONE"/>, never above
  /// <see cref="MAX"/>.</summary>
  /// <param name="announced">The level the message carried; 0 when the sender did not say.</param>
  /// <returns>The level.</returns>
  public static int Negotiate(int announced) => Math.Clamp(announced, NONE, MAX);

  /// <summary>
  /// #3087: this instance's own level, the one source its hello, the integrity answers it sends and its heartbeat all read:
  /// the level its driver registered (<see cref="IntegrityCapabilityAnnouncement"/>), negotiated; <see cref="NONE"/>
  /// without a registration.
  /// </summary>
  /// <param name="announcement">The registered announcement, or null.</param>
  /// <returns>The level.</returns>
  public static int LevelOf(IntegrityCapabilityAnnouncement? announcement) => Negotiate(announcement?.Level ?? NONE);
}

/// <summary>
/// The integrity capability a service's driver registers for the handshake to announce (#3067). The Postgres driver, whose
/// receptors answer position asks with the ids of children placed by correspondence and set a legacy twin aside in it,
/// registers <see cref="IntegrityCapability.SETS_ASIDE_LEGACY_TWINS"/> (#3264); a host without one announces
/// <see cref="IntegrityCapability.NONE"/>.
/// </summary>
/// <param name="Level">The level announced.</param>
/// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryHandshakeTests.cs:Hello_AndHere_CarryTheIntegrityLevelTheServiceRegistered_AndNoneWithoutARegistrationAsync</tests>
public sealed record IntegrityCapabilityAnnouncement(int Level);
