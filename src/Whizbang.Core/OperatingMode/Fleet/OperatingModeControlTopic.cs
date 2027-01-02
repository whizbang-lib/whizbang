// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Text.Json;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// The Whizbang-owned topic the operating-mode control plane travels on (#2713). Every service that registers a
/// transport subscribes to it (one subscription per service, so the instances of a service share it and the database
/// carries a change to the others), publishes its events on it, and receives every fleet request on it.
/// </summary>
/// <remarks>
/// The topic is exempt from the messaging Hold, so an isolated fleet can still be moved further or moved back, except on
/// a broker the environment fence says belongs to another environment (<see cref="OperatingStateSnapshot.ControlPlaneAllowed"/>).
/// The exemption is decided on the payload's own type (<see cref="IsControlMessage"/>): an envelope carries its payload
/// as JSON on the wire, so the type is read from the envelope type it names, and a payload that is an object is judged
/// by its own type, never by what the envelope type claims.
/// </remarks>
/// <docs>operations/operating-mode/system-commands-and-events#control-topic-exemption</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeControlTopicTests.cs</tests>
public static class OperatingModeControlTopic {
  /// <summary>The topic's name.</summary>
  public const string NAME = Whizbang.Contracts.TransportNames.OPERATING_MODE_TOPIC;

  /// <summary>Every control-plane message type, by the name the wire carries.</summary>
  private static readonly FrozenDictionary<string, Type> _types = new[] {
    typeof(RequestOperatingModeChange),
    typeof(OperatingModeChangeRequested),
    typeof(OperatingModeChanged),
    typeof(OperatingModeChangeRejected),
    typeof(EnvironmentRestoreDetected),
    typeof(EnvironmentRebound),
  }.ToFrozenDictionary(t => EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(t)), StringComparer.Ordinal);

  /// <summary>The control-plane message types.</summary>
  public static IReadOnlyCollection<Type> MessageTypes => _types.Values;

  /// <summary>
  /// Whether <paramref name="envelope"/> carries an operating-mode control message, judged by the payload's real type:
  /// the payload object's own type, or, for a payload carried as JSON, the payload type <paramref name="envelopeType"/>
  /// names inside its envelope. Anything else, a wrapper included, is not.
  /// </summary>
  /// <param name="envelope">The envelope.</param>
  /// <param name="envelopeType">The envelope type the publish names, when the payload is carried as JSON.</param>
  /// <returns>Whether it is a control message.</returns>
  public static bool IsControlMessage(IMessageEnvelope envelope, string? envelopeType) {
    ArgumentNullException.ThrowIfNull(envelope);
    return envelope.Payload switch {
      IOperatingModeControlMessage => true,
      JsonElement => PayloadTypeOf(envelopeType) is not null,
      _ => false,
    };
  }

  /// <summary>The control-plane type <paramref name="envelopeType"/> carries, or null when it names none.</summary>
  /// <param name="envelopeType">An envelope type name ("MessageEnvelope`1[[Payload, Assembly]], Whizbang.Core") or a payload type name.</param>
  /// <returns>The payload type, or null.</returns>
  public static Type? PayloadTypeOf(string? envelopeType) {
    if (string.IsNullOrWhiteSpace(envelopeType)) {
      return null;
    }
    var inner = EventTypeMatchingHelper.NormalizeTypeName(EventTypeMatchingHelper.ExtractInnerPayloadTypeName(envelopeType));
    return _types.GetValueOrDefault(inner);
  }

  /// <summary>Where a control message is published: the topic, with the session key and Subject of its type.</summary>
  /// <param name="message">The message.</param>
  /// <param name="service">The publishing service, whose stream keys the session.</param>
  /// <returns>The destination.</returns>
  public static TransportDestination PublishDestination(IOperatingModeControlMessage message, string service) {
    ArgumentNullException.ThrowIfNull(message);
    return ControlPlaneDestination.For(NAME, OperatingModeEventStreams.For(service), message.GetType());
  }

  /// <summary>Where <paramref name="service"/> subscribes: the topic, every message, under the service's own subscription.</summary>
  /// <param name="service">The subscribing service.</param>
  /// <returns>The destination.</returns>
  public static TransportDestination SubscribeDestination(string service) {
    ArgumentException.ThrowIfNullOrWhiteSpace(service);
    return new TransportDestination(NAME, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElementHelper.FromString(service),
    });
  }
}
