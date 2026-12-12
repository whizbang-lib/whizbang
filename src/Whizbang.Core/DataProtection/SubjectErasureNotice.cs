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

  /// <summary>The envelope type a notification is published under: an envelope of <see cref="SubjectErasureNotice"/>.</summary>
  public static string EnvelopeType { get; } = EnvelopeTypeNameHelper.Format(TypeNameFormatter.Format(typeof(SubjectErasureNotice)));

  /// <summary>Where a notification is published: the topic, in the topic's one session, with the notice's Subject.</summary>
  /// <returns>The destination.</returns>
  public static TransportDestination PublishDestination() => throw new NotImplementedException();

  /// <summary>Where <paramref name="service"/> subscribes: the topic, every message, under the service's own subscription.</summary>
  /// <param name="service">The subscribing service.</param>
  /// <returns>The destination.</returns>
  public static TransportDestination SubscribeDestination(string service) => throw new NotImplementedException();

  /// <summary>
  /// The envelope <paramref name="notice"/> is published in: its payload as JSON, with the creation hop of the publishing
  /// instance, so every transport carries it the same way.
  /// </summary>
  /// <param name="notice">The notice.</param>
  /// <param name="instance">The publishing instance, or <see langword="null"/> when none is registered.</param>
  /// <param name="at">When it is published.</param>
  /// <returns>The envelope.</returns>
  public static MessageEnvelope<JsonElement> Envelope(SubjectErasureNotice notice, IServiceInstanceProvider? instance, DateTimeOffset at) =>
    throw new NotImplementedException();

  /// <summary>
  /// Whether <paramref name="envelope"/> carries an erasure notification, judged by the payload's real type: the payload
  /// object's own type, or, for a payload carried as JSON, the payload type <paramref name="envelopeType"/> names. Anything
  /// else is not.
  /// </summary>
  /// <param name="envelope">The envelope.</param>
  /// <param name="envelopeType">The envelope type the publish names, when the payload is carried as JSON.</param>
  /// <returns>Whether it is a notification.</returns>
  public static bool IsNotice(IMessageEnvelope envelope, string? envelopeType) => throw new NotImplementedException();

  /// <summary>The notice <paramref name="message"/> carries, or <see langword="null"/> when it carries no readable one.</summary>
  /// <param name="message">A message received on the topic.</param>
  /// <returns>The notice, or <see langword="null"/>.</returns>
  public static SubjectErasureNotice? Read(TransportMessage message) => throw new NotImplementedException();
}
