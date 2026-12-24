// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Routing;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The receive boundary's rule for an event this service wrote that comes back to it attributed to another service
/// (#3246). Only the owning service writes the events of the namespaces it owns (<see cref="RoutingOptions.OwnedDomains"/>),
/// so an event of an owned type that arrives under another origin is this service's own history, delivered back by a
/// service that only received it: a repair answer or a re-publish that names the sender as every event's origin. Stored,
/// it is a second copy of this service's history filed in the sender's lane, which every comparison with the sender then
/// counts, and an id that answers "known" here though this service's own lane does not hold it.
/// </summary>
/// <remarks>
/// <para>
/// The rule is the type's namespace and the attributed origin, never the id: the id of such an event can be one only a
/// consumer derived (a composite's child under a legacy id) or this service's own id whose copy it has since removed (an
/// ephemeral event), and neither is in this service's store to compare with.
/// </para>
/// <para>
/// An event attributed to this service itself (a loopback on a shared topic, or a scheduled publish delivered back to be
/// handled here) is not returned: its origin is this service. A service with no owned domains, or whose own service id is
/// not known, cannot tell, and the rule refuses nothing.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReturnedOwnEventsTests.cs</tests>
public static class ReturnedOwnEvents {
  /// <summary>
  /// Whether <paramref name="typeName"/> is of a namespace this service owns: one of its own event types.
  /// </summary>
  /// <param name="typeName">A type name in any of the forms the framework writes: the stored or wire type name, or the
  /// envelope type that wraps it.</param>
  /// <param name="ownedDomains">This service's owned domains.</param>
  /// <returns>True when the type's namespace is owned here.</returns>
  /// <exception cref="ArgumentNullException">Thrown when <paramref name="ownedDomains"/> is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReturnedOwnEventsTests.cs:IsOwnType_ATypeOfAnOwnedNamespace_InEveryFormTheFrameworkWrites_IsOwnAsync</tests>
  public static bool IsOwnType(string? typeName, IReadOnlyCollection<string> ownedDomains) {
    ArgumentNullException.ThrowIfNull(ownedDomains);
    // The payload's namespace in every form: an envelope type names its payload's, a stored or wire name its own.
    return ownedDomains.Count > 0 && !string.IsNullOrEmpty(typeName)
      && OwnedNamespaceMatcher.IsOwned(TypeNameFormatter.GetPayloadNamespace(typeName), ownedDomains);
  }

  /// <summary>
  /// Whether an event of <paramref name="typeName"/> attributed to <paramref name="attributedOrigin"/> is this service's
  /// own event delivered back by another service, and so refused at the receive boundary.
  /// </summary>
  /// <param name="typeName">The event's type name, as <see cref="IsOwnType"/> reads it.</param>
  /// <param name="attributedOrigin">The origin the event arrives under: the envelope's source service, or for a child of
  /// a composite the origin the composite names.</param>
  /// <param name="localServiceId">This service's own id; <see cref="Guid.Empty"/> when it is not known.</param>
  /// <param name="ownedDomains">This service's owned domains.</param>
  /// <returns>True when the event is refused.</returns>
  /// <exception cref="ArgumentNullException">Thrown when <paramref name="ownedDomains"/> is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReturnedOwnEventsTests.cs:IsReturned_AnOwnEventUnderAnotherOrigin_IsRefusedAsync</tests>
  public static bool IsReturned(string? typeName, Guid attributedOrigin, Guid localServiceId, IReadOnlyCollection<string> ownedDomains) {
    ArgumentNullException.ThrowIfNull(ownedDomains);
    return localServiceId != Guid.Empty && attributedOrigin != Guid.Empty && attributedOrigin != localServiceId
      && IsOwnType(typeName, ownedDomains);
  }
}
