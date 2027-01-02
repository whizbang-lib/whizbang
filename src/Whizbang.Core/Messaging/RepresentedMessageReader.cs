// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Reads a message this service has no type for as the local type that represents it: the newest one that can hold it. Asked
/// only after no type was found under the message's name, so a message with a type of its own costs nothing here.
/// </summary>
/// <remarks>
/// A type can hold a message when every member it requires is there, every value is of the type its member has, and it
/// protects every member its sender sealed. A message
/// none can hold is refused, with the reasons, and counted; whoever asked for it logs the refusal with the message's id. Once
/// messages carry the hash of their shape, the answer is kept per hash instead of being found for each message.
/// </remarks>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepresentedMessageReadTests.cs</tests>
internal static class RepresentedMessageReader {
  /// <summary>The meter of the refusals.</summary>
  public const string METER_NAME = "Whizbang.MessageRepresentations";

  /// <summary>The counter of refused messages. Tagged by <c>message</c>.</summary>
  public const string REFUSED = "whizbang.messages.representation_refused";

  private static readonly Meter _meter = new(METER_NAME);
  private static readonly Counter<long> _refused = _meter.CreateCounter<long>(
    REFUSED, description: "Messages refused because no local type that represents them can hold them; tagged by message");

  /// <summary>Whether a local type represents the message <paramref name="storedName"/> names.</summary>
  public static bool CanBeAsked(string storedName) => StoredTypeResolver.RepresentationsOf(storedName).Count > 0;

  /// <summary>Reads <paramref name="payload"/>, or returns null when nothing represents the message.</summary>
  /// <param name="storedName">The message's name, as stored.</param>
  /// <param name="payload">The payload, as its sender wrote it.</param>
  /// <param name="contract">Which version it was written as, or null when that isn't known.</param>
  /// <param name="options">The options to read with.</param>
  /// <param name="protectedPayloads">The keys of protected members.</param>
  /// <exception cref="MessageRepresentationRefusedException">Every type that represents the message refuses it.</exception>
  public static object? Read(
      string storedName, JsonElement payload, MessageContractStamp? contract, JsonSerializerOptions options, ProtectedPayloadLeases protectedPayloads) {
    var representations = StoredTypeResolver.RepresentationsOf(storedName);
    if (representations.Count == 0) {
      return null;
    }
    var reasons = new List<string>();
    JsonException? unreadable = null;
    foreach (var representation in _inOrder(representations, contract)) {
      var missing = representation.RequiredMembers.Where(member => !_isGiven(representation.Type, payload, member)).ToList();
      if (missing.Count > 0) {
        reasons.Add($"{_named(representation)} requires {string.Join(", ", missing)}");
        continue;
      }
      var unsealed = representation.UnprotectedMembers.Where(member => _isSealed(representation.Type, payload, member)).ToList();
      if (unsealed.Count > 0) {
        reasons.Add($"{_named(representation)} doesn't protect {string.Join(", ", unsealed)}, which the message does");
        continue;
      }
      try {
        return _readAs(representation.Type, payload, options, protectedPayloads);
      } catch (JsonException e) {
        reasons.Add($"{_named(representation)} can't hold it: {e.Message}");
        unreadable = e;
      }
    }
    _refused.Add(1, new KeyValuePair<string, object?>("message", representations[0].FullName));
    throw new MessageRepresentationRefusedException(storedName, reasons, unreadable);
  }

  // The type made for the version comes first, then the one for any, then the others, the newest first. Without a version
  // (an older sender, or a message that never changed) it is the newest that can hold the payload, which is how it always was.
  private static IEnumerable<MessageRepresentation> _inOrder(IReadOnlyList<MessageRepresentation> representations, MessageContractStamp? contract) =>
    contract is null || representations.Count == 1
      ? representations
      : representations.OrderBy(r => _distanceOf(r.Version, contract.Version));

  private static int _distanceOf(int represented, int written) {
    if (represented == written) {
      return 0;
    }
    return represented == 0 ? 1 : 2;
  }

  /// <summary>Whether one of <paramref name="candidates"/> represents the message <paramref name="storedName"/> names.</summary>
  public static bool IsRepresentedAmong(Dictionary<string, Type> candidates, string storedName) {
    ArgumentNullException.ThrowIfNull(candidates);
    if (MessageRepresentations.Registered.IsEmpty || string.IsNullOrEmpty(storedName)) {
      return false;
    }
    return StoredTypeResolver.RepresentationsOf(storedName).Any(r => _isAmong(candidates, r.Type));
  }

  /// <summary>
  /// The candidate that reads a represented message: the type the service reads this payload as, when it is among
  /// <paramref name="candidates"/>.
  /// </summary>
  /// <exception cref="MessageRepresentationRefusedException">Every type that represents the message refuses it.</exception>
  public static bool TryFindReadType(
      Dictionary<string, Type> candidates, string storedName, JsonElement payload, MessageContractStamp? contract, JsonSerializerOptions options,
      ProtectedPayloadLeases protectedPayloads, [NotNullWhen(true)] out Type? type) {
    type = Read(storedName, payload, contract, options, protectedPayloads)?.GetType();
    if (type is not null && _isAmong(candidates, type)) {
      return true;
    }
    type = null;
    return false;
  }

  private static bool _isAmong(Dictionary<string, Type> candidates, Type type) =>
    candidates.TryGetValue(TypeNameFormatter.NamesOf(type).FullNameWithAssembly, out var candidate) && candidate == type;

  private static object _readAs(Type type, JsonElement payload, JsonSerializerOptions options, ProtectedPayloadLeases protectedPayloads) {
    var typeInfo = StoredTypeResolver.TypeInfoOf(type, options)
      ?? throw new InvalidOperationException($"No JSON metadata is registered for '{TypeNameFormatter.Format(type)}', which represents a message.");
    using var keys = protectedPayloads.EnterForRead(type, payload);
    return payload.Deserialize(typeInfo) ?? throw new JsonException("The payload is null.");
  }

  private static bool _isGiven(Type type, JsonElement payload, string member) =>
    FormerMemberNames.TryGetProperty(type, payload, member, out var value) && value.ValueKind != JsonValueKind.Null;

  private static bool _isSealed(Type type, JsonElement payload, string member) =>
    FormerMemberNames.TryGetProperty(type, payload, member, out var value) && ProtectedEnvelopeJson.IsEnvelope(value);

  private static string _named(MessageRepresentation representation) {
    var version = representation.Version == 0 ? "any version" : "version " + representation.Version.ToString(CultureInfo.InvariantCulture);
    return $"{TypeNameFormatter.NamesOf(representation.Type).Name} ({version})";
  }
}
