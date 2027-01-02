// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The one place a stored or received type name becomes the type it is read as: transports, inbox, outbox, event store
/// and offloaded bodies all ask here (WHIZ617). It answers for the names a type has now and the names it had before a
/// rename, from generated registrations only, with no reflection and no assembly scan; and for the names another service
/// gave a message since, once learned (<see cref="LearnedMessageNames"/>).
/// </summary>
/// <remarks>
/// A message handled in the process that made it already has its type and never asks. The stored name itself is never
/// changed by an answer here: ids, digests, routing and redelivery keep the name the sender used.
/// </remarks>
/// <docs>fundamentals/identity/type-matching</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StoredTypeResolverTests.cs</tests>
[TypeNameAuthority]
public static class StoredTypeResolver {
  /// <summary>
  /// The JSON type info <paramref name="storedName"/> is read with, or null when no type is registered for it. The envelope of
  /// a message that only a local type represents (<c>[RepresentsMessage]</c>) is read with its payload left as it was sent:
  /// which type reads it is decided where it is handled, and what is stored is the sender's.
  /// </summary>
  /// <param name="storedName">The name as stored or sent: of a message, or of its envelope.</param>
  /// <param name="options">The options to build the type info against.</param>
  /// <returns>The type info, or null.</returns>
  public static JsonTypeInfo? TypeInfoOf(string storedName, JsonSerializerOptions options) =>
    JsonContextRegistry.GetTypeInfoByName(storedName, options) ?? _ofALearnedName(storedName, options) ?? _envelopeOfARepresentedMessage(storedName, options);

  /// <summary>The JSON type info a message of <paramref name="type"/> is written with, or null when it is not registered.</summary>
  /// <param name="type">The message's own type.</param>
  /// <param name="options">The options to build the type info against.</param>
  /// <returns>The type info, or null.</returns>
  public static JsonTypeInfo? TypeInfoOf(Type type, JsonSerializerOptions options) =>
    TypeInfoOf(TypeNameFormatter.Format(type), options);

  private static JsonTypeInfo? _ofALearnedName(string storedName, JsonSerializerOptions options) {
    if (LearnedMessageNames.Registered.IsEmpty || string.IsNullOrEmpty(storedName)) {
      return null;
    }
    var message = EnvelopeTypeNameHelper.ExtractInnerTypeName(storedName);
    if (!LearnedMessageNames.Registered.TryGet(message ?? storedName, out var type)) {
      return null;
    }
    var name = TypeNameFormatter.Format(type);
    return JsonContextRegistry.GetTypeInfoByName(message is null ? name : EnvelopeTypeNameHelper.Format(name), options);
  }

  private static JsonTypeInfo? _envelopeOfARepresentedMessage(string storedName, JsonSerializerOptions options) =>
    !MessageRepresentations.Registered.IsEmpty
    && !string.IsNullOrEmpty(storedName)
    && EnvelopeTypeNameHelper.ExtractInnerTypeName(storedName) is { Length: > 0 } message
    && RepresentedMessageReader.CanBeAsked(message)
      ? options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>))
      : null;

  /// <summary>The type <paramref name="storedName"/> is read as.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="type">The type, when this returns true.</param>
  /// <returns>True when a type is registered under the name, or the name was learned.</returns>
  internal static bool TryResolve(string storedName, [NotNullWhen(true)] out Type? type) =>
    JsonContextRegistry.TryGetTypeByName(storedName, out type) || LearnedMessageNames.Registered.TryGet(storedName, out type);

  /// <summary>The one type registered under <paramref name="fullName"/> in any assembly, for a sender whose assembly was renamed.</summary>
  /// <param name="fullName">The full name, without an assembly.</param>
  /// <param name="type">The type, when this returns true.</param>
  /// <returns>True when exactly one type has the name.</returns>
  internal static bool TryResolveInAnyAssembly(string fullName, [NotNullWhen(true)] out Type? type) =>
    JsonContextRegistry.TryGetTypeByFullName(fullName, out type);

  /// <summary>
  /// The stored name (<c>Namespace.Type, Assembly</c>) a composite's inner <c>$type</c> stands for, current or former.
  /// </summary>
  /// <param name="discriminator">The discriminator as its sender wrote it.</param>
  /// <param name="storedName">The stored name, when this returns true.</param>
  /// <returns>True when exactly one registered name has that full name.</returns>
  internal static bool TryGetStoredName(string discriminator, [NotNullWhen(true)] out string? storedName) =>
    JsonContextRegistry.TryGetNameByDiscriminator(discriminator, out storedName);

  /// <summary>
  /// The name a type has now, for a name it was registered under before it was renamed: how to ask again where something
  /// is listed by current names.
  /// </summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="currentName">The current name, when this returns true.</param>
  /// <returns>True when the name is a former one; false for a current name and for a name nothing is registered under.</returns>
  internal static bool TryGetCurrentName(string storedName, [NotNullWhen(true)] out string? currentName) {
    currentName = TryResolve(storedName, out var type) ? TypeNameFormatter.Format(type) : null;
    return currentName is not null
      && !string.Equals(currentName, EventTypeMatchingHelper.NormalizeTypeName(storedName), StringComparison.Ordinal);
  }

  /// <summary>
  /// The local types that stand for the message <paramref name="storedName"/> names (<c>[RepresentsMessage]</c>). Empty for
  /// a message this service has a type for, former names included: that type reads it, and no stand-in is asked.
  /// </summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>The representing types, the newest version first.</returns>
  internal static IReadOnlyList<MessageRepresentation> StandInsOf(string storedName) =>
    MessageRepresentations.Registered.IsEmpty || TryResolve(storedName, out _) ? [] : RepresentationsOf(storedName);

  /// <summary>
  /// The local types that represent the message <paramref name="storedName"/> names, by the name they declare or one another
  /// service gave it since (#3375). Whether this service has a type of its own for it isn't asked (<see cref="StandInsOf"/>).
  /// </summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>The representing types, the newest version first.</returns>
  internal static IReadOnlyList<MessageRepresentation> RepresentationsOf(string storedName) {
    var declared = MessageRepresentations.Registered.Of(storedName);
    return declared.Count == 0 && !MessageRepresentations.Registered.IsEmpty && LearnedMessageNames.Registered.RepresentedNameOf(storedName) is { } name
      ? MessageRepresentations.Registered.Of(name)
      : declared;
  }

  /// <summary>Whether the type <paramref name="storedName"/> is read as is an event, whatever it was called where it was sent.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>True for an event; false for another message, and for a name nothing is registered under.</returns>
  internal static bool IsEvent(string storedName) => TryResolve(storedName, out var type) && typeof(IEvent).IsAssignableFrom(type);

  /// <summary>Whether a local type that stands for the message <paramref name="storedName"/> names is an event.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>True for a represented event.</returns>
  internal static bool IsRepresentedAsEvent(string storedName) =>
    StandInsOf(storedName).Any(static standIn => typeof(IEvent).IsAssignableFrom(standIn.Type));

  /// <summary>
  /// The names a question about an event's namespace is asked of, in order: the name its type has now, then the stored one.
  /// A rename can move a type to a namespace another service owns, or leave a namespace nobody owns.
  /// </summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>One name when the stored one is current or unknown, otherwise two.</returns>
  internal static IReadOnlyList<string> CurrentThenStored(string storedName) =>
    TryGetCurrentName(storedName, out var current) ? [current, storedName] : [storedName];
}
