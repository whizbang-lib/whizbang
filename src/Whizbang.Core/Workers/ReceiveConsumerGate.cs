// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;

namespace Whizbang.Core.Workers;

/// <summary>
/// The "no local consumer" decision both consumer workers make for a received message, in one place so
/// <see cref="TransportConsumerWorker"/> and <see cref="ServiceBusConsumerWorker"/> cannot drift apart.
/// </summary>
/// <remarks>
/// <para>
/// A message nothing on this service consumes is stored settled with <see cref="InboxReceiveDiscard.NO_LOCAL_CONSUMER"/>
/// (#1720), so it is never claimed, copied into the event store or dispatched. The receptor registries alone cannot make
/// that call: an event in an absorbed namespace (<see cref="RoutingOptions.AbsorbedNamespaces"/>) has no consumer here by
/// design and must still reach the event store, so a perspective added later can rebuild from it (#1776). Those
/// exemptions belong to the shared <see cref="IMessageDiscardPolicy"/>, so the gate asks it rather than repeating its
/// namespace matching.
/// </para>
/// <para>
/// The registries are still asked first. The runtime registry is one the policy does not see, and the compile-time
/// registry and the composite check are the decision a host without the worker pipeline (and so without a policy)
/// has always had. The policy can only keep more: it is consulted when the registries find no consumer.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#owned-and-subscribed</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceiveConsumerGateTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:AnUnconsumedEventInAnAbsorbedNamespace_IsStoredLive_SoTheEventStoreCapturesItAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerDropGateTests.cs:HandleMessage_UnconsumedEventInAnAbsorbedNamespace_IsStoredLive_SoTheEventStoreCapturesItAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AbsorbedEventReachesEventStoreTests.cs:AnUnconsumedEventInAnAbsorbedNamespace_IsCopiedIntoTheEventStoreAsync</tests>
internal static class ReceiveConsumerGate {
  /// <summary>The assembly framework control and minted payload types are defined in.</summary>
  private const string FRAMEWORK_ASSEMBLY = "Whizbang.Core";

  /// <summary>
  /// The inner message type of a received message nothing on this service consumes, or <see langword="null"/> when
  /// something does, or when the envelope type cannot say.
  /// </summary>
  /// <param name="envelopeType">The envelope type name the transport carried.</param>
  /// <param name="registry">The consumer registry.</param>
  /// <param name="runtimeRegistry">The runtime receptor registry (integration-test waits, dynamic registrations).</param>
  /// <param name="markerResolver">Recognizes composites, which nothing consumes as such.</param>
  /// <param name="discardPolicy">The shared discard policy, when the worker pipeline registered one.</param>
  /// <returns>The unconsumed inner type, or <see langword="null"/>.</returns>
  /// <remarks>
  /// Unknowable cases keep the message: no envelope type, a format the inner type cannot be read from, and a
  /// body-offload claim, whose wire type nothing consumes but whose real type is restored downstream.
  /// </remarks>
  internal static string? UnconsumedMessageType(
      string? envelopeType,
      IConsumerRegistry registry,
      IReceptorRegistry runtimeRegistry,
      IEventMarkerResolver markerResolver,
      IMessageDiscardPolicy? discardPolicy) {
    if (string.IsNullOrWhiteSpace(envelopeType) || EnvelopeTypeNameHelper.IsBodyClaimEnvelope(envelopeType)) {
      return null;
    }
    var innerMessageType = EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeType);
    if (innerMessageType is null || Keeps(innerMessageType, registry, runtimeRegistry, markerResolver, discardPolicy)) {
      return null;
    }
    return innerMessageType;
  }

  /// <summary>
  /// The reason a received FRAMEWORK control or minted message is discarded on receipt with no inbox row and no other
  /// work (#2091), or <see langword="null"/> when it is kept or is not framework traffic.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Framework traffic (payload types under the reserved <c>whizbang.core</c> namespace, see
  /// <see cref="CommandInboxNaming.IsFrameworkReserved"/>) is re-derived by its producer on the next cycle, so a copy
  /// this service cannot use is worth nothing stored. Storing it settled (#1720) still cost a row per copy, and a copy
  /// that reached dispatch cost real database work; under load either one became the retry and dead-letter loop
  /// #2091 measured. It is discarded here, before the control-class comparison, storage or fan-out, whatever entity
  /// it arrived on: when it is addressed to another service (its <see cref="IMessageEnvelope.Target"/>), or when
  /// nothing on this service consumes it.
  /// </para>
  /// <para>
  /// Domain traffic keeps #1720's durable settled row, and a body-offload claim keeps its message, whose real type is
  /// restored downstream. A service that cannot name itself fails open on the target, as the other target gates do.
  /// </para>
  /// </remarks>
  /// <param name="envelopeType">The envelope type name the transport carried.</param>
  /// <param name="target">The envelope's target service, or null for a broadcast.</param>
  /// <param name="serviceName">This service's name, or null when it cannot know it.</param>
  /// <param name="unconsumed">Whether <see cref="UnconsumedMessageType"/> found no consumer for the message.</param>
  /// <returns><see cref="InboxReceiveDiscard.FOREIGN_TARGET"/>, <see cref="InboxReceiveDiscard.NO_LOCAL_CONSUMER"/>, or
  /// <see langword="null"/>.</returns>
  /// <docs>messaging/transports/transport-consumer#framework-traffic-discarded-on-receipt</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceiveConsumerGateTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerDirectedTargetTests.cs:ForeignTarget_FrameworkMintedMessage_IsDiscardedWithoutARowAsync</tests>
  internal static string? FrameworkDiscardOnReceipt(string? envelopeType, string? target, string? serviceName, bool unconsumed) {
    if (!IsFrameworkMessage(envelopeType)) {
      return null;
    }
    if (target is not null && serviceName is not null && !string.Equals(target, serviceName, StringComparison.Ordinal)) {
      return InboxReceiveDiscard.FOREIGN_TARGET;
    }
    return unconsumed ? InboxReceiveDiscard.NO_LOCAL_CONSUMER : null;
  }

  /// <summary>
  /// The reason a received message of a namespace this service owns is stored settled as an echo, or
  /// <see langword="null"/> when it is handled (#1720, #3246, #3295). The one rule both consumer workers apply.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Only this service writes the events of its owned domains, so an owned event that arrives was written here: attributed
  /// to another service, it was sent back by a service that only received it (<see cref="InboxReceiveDiscard.RETURNED_OWN_EVENT"/>,
  /// <see cref="ReturnedOwnEvents"/>); otherwise it is a loopback of an event this service already stored and handled when
  /// it published it (<see cref="InboxReceiveDiscard.OWNED_ECHO"/>). Whether the message is an event is read from its
  /// payload's type: the envelope type a transport names wraps it (#3295). A command of an owned namespace may come from
  /// any service, so only one whose last hop is this service is an echo (<see cref="InboxReceiveDiscard.SELF_ECHO"/>).
  /// </para>
  /// <para>
  /// A copy whose local handling the publish deferred to its delivery (a scheduled publish) is handled here when it comes
  /// back (#1401), so it is never an echo. A service with no owned domains owns nothing to echo.
  /// </para>
  /// </remarks>
  /// <param name="envelope">The received envelope.</param>
  /// <param name="envelopeType">The envelope type name the transport carried.</param>
  /// <param name="ownedDomains">This service's owned domains.</param>
  /// <param name="serviceName">This service's name, or null when it cannot know it.</param>
  /// <param name="isKnownEvent">Whether a payload type name is one of the event types this service knows.</param>
  /// <param name="localServiceId">This service's own id; <see cref="Guid.Empty"/> when it is not known.</param>
  /// <returns>The reason, or <see langword="null"/>.</returns>
  /// <docs>fundamentals/dispatcher/routing#transport-echo-suppression</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:ALoopbackOfThisServicesOwnEvent_AsTheWireNamesIt_IsStoredSettledAsAnOwnedEchoAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs:ALoopbackOfThisServicesOwnEvent_IsStoredSettledAsAnOwnedEchoAsync</tests>
  internal static string? EchoOnReceipt(
      IMessageEnvelope envelope, string? envelopeType, IReadOnlyCollection<string> ownedDomains, string? serviceName,
      Func<string, bool> isKnownEvent, Guid localServiceId) {
    if (ownedDomains.Count == 0 || envelopeType is null || envelope.DispatchContext.LocalDeferred
        || !OwnedNamespaceMatcher.IsOwned(TypeNameFormatter.GetPayloadNamespace(envelopeType), ownedDomains)) {
      return null;
    }
    if (isKnownEvent(EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeType) ?? envelopeType)) {
      return ReturnedOwnEvents.IsReturned(envelopeType, envelope.SourceServiceId, localServiceId, ownedDomains)
        ? InboxReceiveDiscard.RETURNED_OWN_EVENT
        : InboxReceiveDiscard.OWNED_ECHO;
    }
    return serviceName is not null && envelope.Hops.Count > 0
        && string.Equals(envelope.Hops[^1].ServiceInstance.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)
      ? InboxReceiveDiscard.SELF_ECHO
      : null;
  }

  /// <summary>
  /// <see cref="InboxReceiveDiscard.FOREIGN_TARGET"/> for a message directed at another service, or <see langword="null"/>
  /// for a broadcast, one directed here, or when this service cannot name itself (fail open, as the other target gates).
  /// </summary>
  /// <param name="target">The envelope's target service, or null for a broadcast.</param>
  /// <param name="serviceName">This service's name, or null when it cannot know it.</param>
  /// <returns>The reason, or <see langword="null"/>.</returns>
  /// <docs>fundamentals/messaging/directed-messages</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs:AMessageDirectedAtAnotherService_IsStoredSettledAsAForeignTargetAsync</tests>
  internal static string? ForeignTarget(string? target, string? serviceName) =>
    target is null || serviceName is null || string.Equals(target, serviceName, StringComparison.Ordinal)
      ? null
      : InboxReceiveDiscard.FOREIGN_TARGET;

  /// <summary>
  /// The event types this service knows when it starts receiving, normalized: those it consumes (the consumer registry) and
  /// those its perspectives fold (<see cref="IEventTypeProvider"/>), as the receive rules compare them.
  /// </summary>
  /// <param name="registry">The consumer registry.</param>
  /// <param name="eventTypeProvider">The event type provider (the defaults register one that knows none).</param>
  /// <returns>The normalized type names.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs:ALoopbackOfThisServicesOwnEvent_IsStoredSettledAsAnOwnedEchoAsync</tests>
  internal static HashSet<string> KnownEventTypeNames(IConsumerRegistry registry, IEventTypeProvider eventTypeProvider) {
    var known = new HashSet<string>(registry.GetConsumedEventTypes().Select(EventTypeMatchingHelper.NormalizeTypeName), StringComparer.Ordinal);
    if (eventTypeProvider.IsAvailable) {
      known.UnionWith(eventTypeProvider.GetEventTypes().Select(t => EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(t))));
    }
    return known;
  }

  /// <summary>
  /// Whether <paramref name="typeName"/> names one of the <paramref name="known"/> event types, by its current name or a
  /// former one: an instance not yet released since a rename still sends the former name.
  /// </summary>
  /// <param name="known">The known event types (<see cref="KnownEventTypeNames"/>).</param>
  /// <param name="typeName">The payload's type name as received.</param>
  /// <returns>True when the event is known here.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ServiceBusConsumerWorkerEchoTests.cs:ThisServicesOwnEvent_UnderItsFormerName_AttributedToAnotherService_IsStoredSettledAsReturnedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:ThisServicesOwnEvent_UnderItsFormerName_AttributedToAnotherService_IsStoredSettledAsReturnedAsync</tests>
  internal static bool IsKnownEvent(HashSet<string> known, string typeName) =>
    known.Contains(EventTypeMatchingHelper.NormalizeTypeName(typeName))
    || (StoredTypeResolver.TryGetCurrentName(typeName, out var current) && known.Contains(current));

  /// <summary>
  /// Whether this service handles the event <paramref name="typeName"/> names: one it knows, or one a known local type stands
  /// for. Not a question for the echo rule: a service with no type of its own for an event never wrote it, so a stand-in must
  /// not make the event look like this service's own coming back.
  /// </summary>
  /// <param name="known">The known event types (<see cref="KnownEventTypeNames"/>).</param>
  /// <param name="typeName">The payload's type name as received.</param>
  /// <returns>True when the event is handled here.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:AnEventALocalTypeRepresents_IsStoredLiveAsAnEventAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerStoresBeforeSkippingTests.cs:ARepresentedEventInAnOwnedNamespace_IsNeverTakenForThisServicesOwnAsync</tests>
  internal static bool IsHandledEvent(HashSet<string> known, string typeName) =>
    IsKnownEvent(known, typeName)
    || StoredTypeResolver.StandInsOf(typeName).Any(standIn => known.Contains(TypeNameFormatter.Format(standIn.Type)));

  /// <summary>
  /// This service's name for the target gates, or <see langword="null"/> when it cannot know it: no instance provider,
  /// or the provider's unknown identity, which is not a name and must never make every targeted message look foreign.
  /// </summary>
  /// <param name="instanceProvider">The service instance provider, if one is registered.</param>
  /// <returns>The service name, or null.</returns>
  internal static string? KnownServiceName(IServiceInstanceProvider? instanceProvider) {
    var name = instanceProvider?.ServiceName;
    return string.Equals(name, ServiceInstanceInfo.Unknown.ServiceName, StringComparison.Ordinal) ? null : name;
  }

  /// <summary>
  /// True when the envelope carries a framework payload type (the reserved <c>whizbang.core</c> namespace, defined in
  /// the framework assembly when the name is assembly-qualified), excluding the body-offload claim, which stands in for
  /// a message of any type.
  /// </summary>
  /// <param name="envelopeType">The envelope type name the transport carried.</param>
  /// <returns>True for framework control or minted traffic.</returns>
  internal static bool IsFrameworkMessage(string? envelopeType) {
    if (string.IsNullOrWhiteSpace(envelopeType) || EnvelopeTypeNameHelper.IsBodyClaimEnvelope(envelopeType)) {
      return false;
    }
    var inner = EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeType);
    if (inner is null) {
      return false;
    }
    var comma = inner.IndexOf(',', StringComparison.Ordinal);
    var fullName = comma < 0 ? inner : inner[..comma];
    // An assembly-qualified name must name the framework assembly itself: a host's own types can sit under a namespace
    // that starts with the reserved one (a test assembly does), and those are domain traffic.
    if (comma >= 0) {
      var assembly = inner[(comma + 1)..];
      var nextComma = assembly.IndexOf(',', StringComparison.Ordinal);
      var assemblyName = (nextComma < 0 ? assembly : assembly[..nextComma]).Trim();
      if (!string.Equals(assemblyName, FRAMEWORK_ASSEMBLY, StringComparison.OrdinalIgnoreCase)) {
        return false;
      }
    }
    var lastDot = fullName.LastIndexOf('.');
    return lastDot > 0 && CommandInboxNaming.IsFrameworkReserved(fullName[..lastDot]);
  }

  /// <summary>
  /// Whether this service keeps a received message of the given payload type: something here consumes it, it is a
  /// composite (consumed by the fan-out), or the discard policy keeps it (an absorbed namespace, a tag this host acts
  /// on). The one decision the receive boundary and stream integrity's filters share (#2058).
  /// </summary>
  /// <param name="innerMessageType">The payload type name.</param>
  /// <param name="registry">The consumer registry; null keeps nothing on its account.</param>
  /// <param name="runtimeRegistry">The runtime receptor registry.</param>
  /// <param name="markerResolver">Recognizes composites; null recognizes none.</param>
  /// <param name="discardPolicy">The shared discard policy, when the worker pipeline registered one.</param>
  /// <returns>True when the message is kept.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ConsumedMessageTypesTests.cs</tests>
  internal static bool Keeps(
      string innerMessageType,
      IConsumerRegistry? registry,
      IReceptorRegistry runtimeRegistry,
      IEventMarkerResolver? markerResolver,
      IMessageDiscardPolicy? discardPolicy) =>
    // #2329: a retired type is never kept, even where a registry still names a consumer for it.
    discardPolicy?.IsRetired(innerMessageType) != true
    && (registry?.HasAnyConsumer(innerMessageType) == true
      || runtimeRegistry.HasAnyRuntimeReceptors(innerMessageType)
      || CompositeInboxFanout.IsCompositeWireType(innerMessageType, markerResolver)
      // No policy (a host without the worker pipeline) keeps the registry-only decision. The receive gate's topic and
      // subscription are not part of the decision: the policy derives the namespace from the payload type, since a
      // transport's topic can be a queue name.
      || discardPolicy?.EvaluateReceive(innerMessageType, string.Empty, string.Empty).ShouldDiscard == false);
}
