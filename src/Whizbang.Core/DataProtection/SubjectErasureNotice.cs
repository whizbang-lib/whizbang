// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The broker notification the central service publishes after a destroy commits (#3066): the erasure feed's head, and
/// nothing else. A service that receives it wakes its <see cref="SubjectErasureFollower"/>, which pulls the feed from its
/// cursor as it always does; the notification never erases anything itself, and a missed, repeated or out-of-order one
/// changes nothing, because the feed stays the source of truth.
/// </summary>
/// <param name="Sequence">The feed's head after the destroy.</param>
/// <docs>fundamentals/security/central-service#erasure-notifications</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureTopicTests.cs</tests>
public sealed record SubjectErasureNotice(long Sequence) : IControlPlaneMessage;

/// <summary>
/// The Whizbang-owned topic erasure notifications travel on (#3066), modeled on the operating-mode control topic: every
/// service that follows the central service subscribes once, under one subscription per service, and the notifications
/// are published directly on the transport, never through the outbox or business routing.
/// </summary>
/// <remarks>
/// Like the control topic, it is exempt from the messaging Hold (a notification only wakes the follower, whose key-store
/// calls are infrastructure that every mode allows), except on a broker the environment fence says belongs to another
/// environment. The exemption is decided on the payload's own type (<see cref="IsNotice"/>).
/// </remarks>
/// <docs>fundamentals/security/central-service#erasure-notifications</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureTopicTests.cs</tests>
public static class SubjectErasureTopic {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The topic's name.</summary>
  public const string NAME = "whizbang.subject-erasure";
#pragma warning restore CA1707

  // Every notification travels in one broker session, so a session-enabled subscription keeps them in order.
  private static readonly Guid _session = Guid.Parse("5d0c8e3a-7b19-4f62-9a4d-2e6b1f83c057");

  private static readonly string _payloadType = EventTypeMatchingHelper.NormalizeTypeName(TypeNameFormatter.Format(typeof(SubjectErasureNotice)));

  private const string SEQUENCE = "sequence";

  /// <summary>The envelope type a notification is published under: an envelope of <see cref="SubjectErasureNotice"/>.</summary>
  public static string EnvelopeType { get; } = EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(SubjectErasureNotice)));

  /// <summary>Where a notification is published: the topic, in the topic's one session, with the notice's Subject.</summary>
  /// <returns>The destination.</returns>
  public static TransportDestination PublishDestination() =>
    ControlPlaneDestination.For(NAME, _session, typeof(SubjectErasureNotice));

  /// <summary>Where <paramref name="service"/> subscribes: the topic, every message, under the service's own subscription.</summary>
  /// <param name="service">The subscribing service.</param>
  /// <returns>The destination.</returns>
  public static TransportDestination SubscribeDestination(string service) {
    ArgumentException.ThrowIfNullOrWhiteSpace(service);
    return new TransportDestination(NAME, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElementHelper.FromString(service),
    });
  }

  /// <summary>
  /// The envelope <paramref name="notice"/> is published in: its payload as JSON, with the creation hop of the publishing
  /// instance, so every transport carries it the same way.
  /// </summary>
  /// <param name="notice">The notice.</param>
  /// <param name="instance">The publishing instance, or <see langword="null"/> when none is registered.</param>
  /// <param name="at">When it is published.</param>
  /// <returns>The envelope.</returns>
  public static MessageEnvelope<JsonElement> Envelope(SubjectErasureNotice notice, IServiceInstanceProvider? instance, DateTimeOffset at) {
    ArgumentNullException.ThrowIfNull(notice);
    // Written by hand: one number, so no serializer context is needed on either side (AOT).
    var payload = JsonElement.Parse("{\"" + SEQUENCE + "\":" + notice.Sequence.ToString(CultureInfo.InvariantCulture) + "}");
    return new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = payload,
      Hops = [ControlPlaneHop.Create(typeof(SubjectErasureNotice), instance, at)],
      DispatchContext = new MessageDispatchContext { Mode = Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
  }

  /// <summary>
  /// Whether <paramref name="envelope"/> carries an erasure notification, judged by the payload's real type: the payload
  /// object's own type, or, for a payload carried as JSON, the payload type <paramref name="envelopeType"/> names. Anything
  /// else is not.
  /// </summary>
  /// <param name="envelope">The envelope.</param>
  /// <param name="envelopeType">The envelope type the publish names, when the payload is carried as JSON.</param>
  /// <returns>Whether it is a notification.</returns>
  public static bool IsNotice(IMessageEnvelope envelope, string? envelopeType) {
    ArgumentNullException.ThrowIfNull(envelope);
    return envelope.Payload switch {
      SubjectErasureNotice => true,
      JsonElement => _namesNotice(envelopeType),
      _ => false,
    };
  }

  /// <summary>The notice <paramref name="message"/> carries, or <see langword="null"/> when it carries no readable one.</summary>
  /// <param name="message">A message received on the topic.</param>
  /// <returns>The notice, or <see langword="null"/>.</returns>
  public static SubjectErasureNotice? Read(TransportMessage message) =>
    message.Envelope.Payload switch {
      SubjectErasureNotice notice => notice,
      JsonElement { ValueKind: JsonValueKind.Object } json when _namesNotice(message.EnvelopeType)
        && json.TryGetProperty(SEQUENCE, out var sequence) && sequence.ValueKind == JsonValueKind.Number
        && sequence.TryGetInt64(out var value) => new SubjectErasureNotice(value),
      _ => null,
    };

  private static bool _namesNotice(string? envelopeType) =>
    !string.IsNullOrWhiteSpace(envelopeType)
    && string.Equals(EventTypeMatchingHelper.NormalizeTypeName(EventTypeMatchingHelper.ExtractInnerPayloadTypeName(envelopeType)),
      _payloadType, StringComparison.Ordinal);
}
