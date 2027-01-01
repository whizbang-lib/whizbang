// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Linq;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Helper for determining if a message type name matches a known event type.
/// Handles assembly-qualified names with and without version information.
/// </summary>
#pragma warning disable RS0030 // the one place the raw type-name sources (Type.FullName, AssemblyQualifiedName, Assembly.FullName) are allowed (issue #698)
[TypeNameAuthority]
public static class EventTypeMatchingHelper {
  /// <summary>
  /// Returns the INNERMOST payload type name of a wrapped message type, unwrapping
  /// <c>MessageEnvelope`1[[Inner, Assembly]]</c> layers (including nested wrapping); a name
  /// with no envelope wrapper passes through unchanged. Pure string scanning — an
  /// old-build assembly-qualified name that the current build cannot resolve still
  /// unwraps, which is exactly the case where policy decisions must not throw.
  /// Every policy keyed on "what IS this message" must use this: the wrapper is a known,
  /// subscribed transport type, and judging it instead of the payload is the
  /// wrapper-blindness behind #664's disabled-subsystem livelock.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One parser over the type-name grammar; splitting it would spread the name's forms across methods a reader must recompose.")]
  public static string ExtractInnerPayloadTypeName(string messageTypeName) {
    if (string.IsNullOrEmpty(messageTypeName)) {
      return messageTypeName;
    }
    var current = messageTypeName;
    // Bounded: real wrapping is one layer, doubly-wrapped storms were two. Eight is a
    // runaway guard, not a design point.
    for (var depth = 0; depth < 8; depth++) {
      var marker = current.IndexOf("MessageEnvelope`1[[", StringComparison.Ordinal);
      if (marker < 0) {
        return current;
      }
      var start = marker + "MessageEnvelope`1[[".Length;
      // The inner name runs to the matching "]]"; generic INNER payloads carry their own
      // bracket nesting, so track depth instead of taking the first "]]".
      var i = start;
      var nest = 0;
      while (i < current.Length - 1) {
        if (current[i] == '[') {
          nest++;
        } else if (current[i] == ']') {
          if (nest == 0 && current[i + 1] == ']') {
            break;
          }
          nest--;
        }
        i++;
      }
      if (i >= current.Length - 1) {
        // Malformed bracketing: fail safe by returning the input untouched — discard
        // policies require a positive match.
        return messageTypeName;
      }
      current = current[start..i];
    }
    return current;
  }

  /// <summary>
  /// Normalizes an assembly-qualified type name by removing version, culture, and public key token information.
  /// Handles both simple types and nested generic types (e.g., MessageEnvelope`1[[PayloadType, Assembly]]).
  /// This ensures consistent type name matching across different contexts (e.g., event matching, routing, serialization).
  /// Note: Nested type names retain the CLR format with + separator (e.g., "Outer+Nested").
  /// </summary>
  /// <param name="assemblyQualifiedTypeName">The assembly-qualified type name to normalize</param>
  /// <returns>Normalized type name with version information stripped</returns>
  /// <example>
  /// Simple type:
  /// Input:  "MyApp.Events.ProductCreatedEvent, MyApp.Contracts, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"
  /// Output: "MyApp.Events.ProductCreatedEvent, MyApp.Contracts"
  ///
  /// Generic type:
  /// Input:  "MessageEnvelope`1[[MyApp.ProductCreatedEvent, MyApp, Version=1.0.0.0, Culture=neutral]], Whizbang.Core, Version=1.0.0.0"
  /// Output: "MessageEnvelope`1[[MyApp.ProductCreatedEvent, MyApp]], Whizbang.Core"
  ///
  /// Nested type (CLR format with + preserved):
  /// Input:  "MyApp.AuthContracts+LoginCommand, MyApp, Version=1.0.0.0"
  /// Output: "MyApp.AuthContracts+LoginCommand, MyApp"
  /// </example>
  public static string NormalizeTypeName(string assemblyQualifiedTypeName) {
    if (string.IsNullOrEmpty(assemblyQualifiedTypeName)) {
      return assemblyQualifiedTypeName;
    }

    // Only a ", Version=" segment starts the stripping below, so a name without "Version=" is already normalized.
    // That is the wire form the framework stores ("Type, Assembly"), and every by-name lookup normalizes its key
    // first: return it as it is rather than copy it per lookup (#1756).
    if (!assemblyQualifiedTypeName.Contains("Version=", StringComparison.Ordinal)) {
      return assemblyQualifiedTypeName;
    }

    // Strip ", Version=..., Culture=..., PublicKeyToken=..." segments from assembly-qualified names.
    // Uses string scanning instead of regex to avoid backtracking timeouts on long/nested generic types.
    var result = new System.Text.StringBuilder(assemblyQualifiedTypeName.Length);
    var span = assemblyQualifiedTypeName.AsSpan();
    var i = 0;

    while (i < span.Length) {
      // Check for ", Version=" pattern (with optional whitespace after comma)
      if (i + 2 < span.Length && span[i] == ',' && _isVersionStart(span, i)) {
        // Skip this segment: advance past ", Version=value" and any following ", Culture=value", ", PublicKeyToken=value"
        i = _skipAssemblyMetadata(span, i);
      } else {
        result.Append(span[i]);
        i++;
      }
    }

    return result.ToString();
  }

  /// <summary>
  /// A type name with its assembly part cut off: <c>Namespace.Type, Assembly, Version=...</c> becomes
  /// <c>Namespace.Type</c>, and <c>Outer`1[[Inner.Type, Inner.Asm]], Outer.Asm</c> becomes
  /// <c>Outer`1[[Inner.Type, Inner.Asm]]</c>: the cut is at the first comma outside the generic-argument brackets.
  /// A name with no such comma is returned whole, trimmed.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MultiPassMessageTypeBinderCoverageTests.cs:BindWithDiagnostics_GenericLookingNameWithNoMatch_TracksBracketDepthAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MultiPassMessageTypeBinderCoverageTests.cs:BindWithDiagnostics_ARegisteredFullNameWithNoAssemblyQualifier_HitsPass3Async</tests>
  internal static string ExtractTypeFullName(string assemblyQualifiedName) {
    var depth = 0;
    for (var i = 0; i < assemblyQualifiedName.Length; i++) {
      var c = assemblyQualifiedName[i];
      if (c == '[') {
        depth++;
      } else if (c == ']') {
        depth--;
      } else if (c == ',' && depth == 0) {
        return assemblyQualifiedName[..i].Trim();
      }
    }
    return assemblyQualifiedName.Trim();
  }

  private static bool _isVersionStart(ReadOnlySpan<char> span, int commaIndex) {
    var j = commaIndex + 1;
    // Skip whitespace after comma
    while (j < span.Length && span[j] == ' ') { j++; }
    // Check for "Version="
    return j + 8 <= span.Length && span.Slice(j, 8).SequenceEqual("Version=".AsSpan());
  }

  private static int _skipAssemblyMetadata(ReadOnlySpan<char> span, int start) {
    // Skip ", Version=value" then optionally ", Culture=value" and ", PublicKeyToken=value"
    var i = start;
    // Skip up to 3 metadata segments (Version, Culture, PublicKeyToken)
    for (var seg = 0; seg < 3 && i < span.Length; seg++) {
      if (span[i] != ',') { break; }
      var j = i + 1;
      while (j < span.Length && span[j] == ' ') { j++; }
      // Check if this is a known metadata key
      if (_startsWithMetadataKey(span, j)) {
        // Skip to end of value (next comma, ']', or end)
        i = j;
        while (i < span.Length && span[i] != ',' && span[i] != ']') { i++; }
      } else {
        break;
      }
    }
    return i;
  }

  private static bool _startsWithMetadataKey(ReadOnlySpan<char> span, int pos) {
    return _startsWith(span, pos, "Version=") ||
           _startsWith(span, pos, "Culture=") ||
           _startsWith(span, pos, "PublicKeyToken=");
  }

  private static bool _startsWith(ReadOnlySpan<char> span, int pos, string prefix) {
    return pos + prefix.Length <= span.Length &&
           span.Slice(pos, prefix.Length).SequenceEqual(prefix.AsSpan());
  }

  /// <summary>
  /// Determines if the given message type name matches any of the provided event types.
  /// Supports assembly-qualified names with and without version information.
  /// Uses NormalizeTypeName for consistent type name matching.
  /// </summary>
  /// <param name="messageTypeName">The message type name to check (may be assembly-qualified)</param>
  /// <param name="eventTypes">Collection of known event types</param>
  /// <returns>True if the message type is an event, false otherwise</returns>
  public static bool IsEventType(string messageTypeName, IEnumerable<Type> eventTypes) {
    if (string.IsNullOrEmpty(messageTypeName)) {
      return false;
    }

    // Normalize message type name to "FullName, AssemblyName" format (strip version info)
    var normalizedMessageType = NormalizeTypeName(messageTypeName);

    // Check if any event type matches
    return eventTypes.Any(et => {
      // Each event type's names are read once and kept: this runs on a receive the registries could not classify, and
      // reading them here allocated for every event type on every such receive (#2548)
      var names = TypeNameFormatter.NamesOf(et);
      var etNormalized = names.FullNameWithAssembly;

      // Three matching strategies (ordered by specificity):
      // 1. Exact match on full assembly-qualified name (includes version)
      // 2. Match on FullName + AssemblyName (no version)
      // 3. Match normalized forms (strips version from both sides)
      return names.QualifiedName == messageTypeName ||
             etNormalized == messageTypeName ||
             etNormalized == normalizedMessageType;
    });
  }

  /// <summary>
  /// Builds the canonical normalized lookup from a perspective's candidate event types, used to
  /// resolve a stored <c>EventType</c> string back to its concrete <see cref="Type"/>.
  /// This is the ONE strategy every event-store read path shares (replacing the hand-rolled
  /// per-store type maps); keys cover every form a producer may have written:
  /// the storage form "FullName, AssemblyName" (what <see cref="TypeNameFormatter.Format"/> and
  /// <c>AppendAsync</c> write — also the normalized form of an assembly-qualified name),
  /// the bare <see cref="Type.FullName"/>, and the simple <see cref="MemberInfo.Name"/>.
  /// AOT-safe: uses only compile-time type metadata, no reflection-based binding.
  /// </summary>
  /// <param name="candidateTypes">The event types the caller is willing to materialize (e.g. a perspective's known types).</param>
  /// <returns>A case-sensitive lookup keyed by every normalized name form, mapping to the concrete type.</returns>
  public static Dictionary<string, Type> BuildTypeLookup(IReadOnlyList<Type> candidateTypes) {
    ArgumentNullException.ThrowIfNull(candidateTypes);

    var lookup = new Dictionary<string, Type>(candidateTypes.Count * 3, StringComparer.Ordinal);
    foreach (var type in candidateTypes) {
      var names = TypeNameFormatter.NamesOf(type);
      var assemblyName = names.AssemblyName;
      if (names.FullName is { } fullName) {
        if (assemblyName is not null) {
          // Storage form — identical to NormalizeTypeName(AssemblyQualifiedName) and to Format(type).
          lookup[fullName + ", " + assemblyName] = type;
        }
        lookup[fullName] = type;
      }
      // Simple-name fallback (last resort; mirrors the legacy per-store maps).
      lookup[names.Name] = type;
    }
    return lookup;
  }

  /// <summary>
  /// Resolves a stored <c>EventType</c> string against a lookup built by <see cref="BuildTypeLookup"/>.
  /// Tries the type's current names first (<see cref="TryResolveCurrentName"/>), then a former name the type was
  /// registered under, so an event stored before a rename is still read. Returns <c>false</c> when the type is not among
  /// the candidates — the caller skips the event, since a perspective only materializes its own registered types.
  /// </summary>
  /// <param name="lookup">A lookup produced by <see cref="BuildTypeLookup"/>.</param>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="resolved">The resolved concrete type when this returns <c>true</c>.</param>
  /// <returns><c>true</c> if the stored type name maps to a candidate type; otherwise <c>false</c>.</returns>
  /// <tests>tests/Whizbang.Core.Tests/Minting/MintedTypeRenameCompatibilityTests.cs:TryResolveType_OldName_ResolvesToTheMovedTypeTheReaderAskedForAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Minting/MintedTypeRenameCompatibilityTests.cs:TryResolveType_OldNameOfATypeTheReaderDidNotAskFor_DoesNotResolveAsync</tests>
  public static bool TryResolveType(
      Dictionary<string, Type> lookup,
      string storedTypeName,
      [NotNullWhen(true)] out Type? resolved) {
    if (TryResolveCurrentName(lookup, storedTypeName, out resolved)) {
      return true;
    }

    // A former name is registered against the type it became. The lookup still decides: a former name widens how a
    // candidate is found, never which types are candidates.
    if (StoredTypeResolver.TryResolve(storedTypeName, out var renamed)
        && lookup.TryGetValue(TypeNameFormatter.NamesOf(renamed).FullNameWithAssembly, out var candidate)
        && candidate == renamed) {
      resolved = candidate;
      return true;
    }
    return false;
  }

  /// <summary>
  /// <see cref="TryResolveType"/> by the names the type has now, ignoring former names. For a caller whose answer
  /// depends on the stored name itself, such as an id or a digest computed from it, where today's type under an old
  /// name would give a different result.
  /// </summary>
  /// <param name="lookup">A lookup produced by <see cref="BuildTypeLookup"/>.</param>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="resolved">The resolved concrete type when this returns <c>true</c>.</param>
  /// <returns><c>true</c> if the stored name is a current name of a candidate type; otherwise <c>false</c>.</returns>
  /// <tests>tests/Whizbang.Core.Tests/Minting/MintedTypeRenameCompatibilityTests.cs:TryResolveCurrentName_OldName_DoesNotResolveAsync</tests>
  internal static bool TryResolveCurrentName(
      Dictionary<string, Type> lookup,
      string storedTypeName,
      [NotNullWhen(true)] out Type? resolved) {
    ArgumentNullException.ThrowIfNull(lookup);

    resolved = null;
    if (string.IsNullOrEmpty(storedTypeName)) {
      return false;
    }

    if (lookup.TryGetValue(storedTypeName, out resolved)) {
      return true;
    }

    var normalized = NormalizeTypeName(storedTypeName);
    return lookup.TryGetValue(normalized, out resolved);
  }

  /// <summary>
  /// Whether a read typed as <typeparamref name="TMessage"/> returns an event stored under
  /// <paramref name="storedTypeName"/>: it is that type's current name or a former one. A stream holds events of many
  /// types, and another type's body read as this one is an event nobody stored, often with no error to show for it.
  /// </summary>
  /// <typeparam name="TMessage">The type the caller reads. An interface or an abstract type is no event's stored type, so
  /// a read typed as one is not narrowed.</typeparam>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <returns><c>true</c> when the event belongs in the read.</returns>
  /// <docs>fundamentals/identity/type-matching</docs>
  /// <tests>tests/Whizbang.Core.Tests/Minting/MintedTypeRenameCompatibilityTests.cs:IsReadAs_TakesTheTypesOwnNames_AndNoOtherTypesAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Minting/MintedTypeRenameCompatibilityTests.cs:IsReadAs_AnInterface_IsNotNarrowedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreFormerNameReadTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventStoreFormerNameReadTests.cs</tests>
  public static bool IsReadAs<TMessage>(string storedTypeName) =>
    TypedRead<TMessage>.Lookup is not { } lookup || TryResolveType(lookup, storedTypeName, out _);

  /// <summary>
  /// <see cref="IsReadAs{TMessage}(string)"/>, and for a message this service has no type for, whether
  /// <typeparamref name="TMessage"/> is the local type that reads this payload (<c>[RepresentsMessage]</c>).
  /// </summary>
  /// <typeparam name="TMessage">The type a stream is read as.</typeparam>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="payload">The stored payload.</param>
  /// <param name="contract">Which version it was written as, as its metadata says, or null when that isn't known.</param>
  /// <param name="options">The options the payload is read with.</param>
  /// <param name="protectedPayloads">The keys of protected members.</param>
  /// <exception cref="MessageRepresentationRefusedException"><typeparamref name="TMessage"/> represents the message, and no local type can hold it.</exception>
  /// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreRepresentedReadTests.cs:TypedReads_ReadOnlyWhatTheirTypeHoldsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventStoreRepresentedReadTests.cs:TypedReads_ReadOnlyWhatTheirTypeHoldsAsync</tests>
  public static bool IsReadAs<TMessage>(
      string storedTypeName, string payload, Observability.MessageContractStamp? contract, JsonSerializerOptions options, DataProtection.ProtectedPayloadLeases protectedPayloads) =>
    IsReadAs<TMessage>(storedTypeName)
    || TryResolveReadType(TypedRead<TMessage>.Lookup!, storedTypeName, payload, contract, options, protectedPayloads, out _);

  /// <summary><see cref="IsReadAs{TMessage}(string, string, Observability.MessageContractStamp?, JsonSerializerOptions, DataProtection.ProtectedPayloadLeases)"/> for a payload that is JSON already.</summary>
  /// <typeparam name="TMessage">The type a stream is read as.</typeparam>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="payload">The stored payload.</param>
  /// <param name="contract">Which version it was written as, as its metadata says, or null when that isn't known.</param>
  /// <param name="options">The options the payload is read with.</param>
  /// <param name="protectedPayloads">The keys of protected members.</param>
  public static bool IsReadAs<TMessage>(
      string storedTypeName, JsonElement payload, Observability.MessageContractStamp? contract, JsonSerializerOptions options, DataProtection.ProtectedPayloadLeases protectedPayloads) =>
    IsReadAs<TMessage>(storedTypeName)
    || TryResolveReadType(TypedRead<TMessage>.Lookup!, storedTypeName, payload, contract, options, protectedPayloads, out _);

  /// <summary>
  /// The candidate a stored event is read as: <see cref="TryResolveType"/>, and for a message this service has no type for,
  /// the local type that represents it (<c>[RepresentsMessage]</c>). For reads only: whoever asks what an event is, rather
  /// than how to read it, asks <see cref="TryResolveType"/>.
  /// </summary>
  /// <remarks>
  /// Which type reads a represented message depends on its payload and is one answer for the whole service. When that type
  /// isn't a candidate the event is not for this reader, and is skipped like any other.
  /// </remarks>
  /// <param name="lookup">A lookup produced by <see cref="BuildTypeLookup"/>.</param>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="payload">The stored payload.</param>
  /// <param name="contract">Which version it was written as, as its metadata says, or null when that isn't known.</param>
  /// <param name="options">The options the payload is read with.</param>
  /// <param name="protectedPayloads">The keys of protected members.</param>
  /// <param name="resolved">The type, when this returns true.</param>
  /// <returns>True when the event is read as a candidate.</returns>
  /// <exception cref="MessageRepresentationRefusedException">A candidate represents the message, and no local type can hold it.</exception>
  /// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepresentedMessageReadTests.cs:AStoredEvent_IsReadByWhoeverHandlesTheTypeThatHoldsItAsync</tests>
  public static bool TryResolveReadType(
      Dictionary<string, Type> lookup, string storedTypeName, JsonElement payload, Observability.MessageContractStamp? contract, JsonSerializerOptions options,
      DataProtection.ProtectedPayloadLeases protectedPayloads, [NotNullWhen(true)] out Type? resolved) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(protectedPayloads);
    return TryResolveType(lookup, storedTypeName, out resolved)
      || (RepresentedMessageReader.IsRepresentedAmong(lookup, storedTypeName)
        && RepresentedMessageReader.TryFindReadType(lookup, storedTypeName, payload, contract, options, protectedPayloads, out resolved));
  }

  /// <summary><see cref="TryResolveReadType(Dictionary{string, Type}, string, JsonElement, Observability.MessageContractStamp?, JsonSerializerOptions, DataProtection.ProtectedPayloadLeases, out Type?)"/>
  /// for a payload read as text, which is parsed only when a local type represents the message.</summary>
  /// <param name="lookup">A lookup produced by <see cref="BuildTypeLookup"/>.</param>
  /// <param name="storedTypeName">The stored <c>EventType</c> string from the event row.</param>
  /// <param name="payload">The stored payload.</param>
  /// <param name="contract">Which version it was written as, as its metadata says, or null when that isn't known.</param>
  /// <param name="options">The options the payload is read with.</param>
  /// <param name="protectedPayloads">The keys of protected members.</param>
  /// <param name="resolved">The type, when this returns true.</param>
  /// <returns>True when the event is read as a candidate.</returns>
  public static bool TryResolveReadType(
      Dictionary<string, Type> lookup, string storedTypeName, string payload, Observability.MessageContractStamp? contract, JsonSerializerOptions options,
      DataProtection.ProtectedPayloadLeases protectedPayloads, [NotNullWhen(true)] out Type? resolved) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(protectedPayloads);
    if (TryResolveType(lookup, storedTypeName, out resolved)) {
      return true;
    }
    if (payload is null || !RepresentedMessageReader.IsRepresentedAmong(lookup, storedTypeName)) {
      return false;
    }
    using var document = JsonDocument.Parse(payload);
    return RepresentedMessageReader.TryFindReadType(lookup, storedTypeName, document.RootElement, contract, options, protectedPayloads, out resolved);
  }

  // One lookup per type for the life of the process, so a typed read builds nothing.
  private static class TypedRead<TMessage> {
#pragma warning disable S2743 // A lookup per type is the point: each typed read keeps its own.
    internal static readonly Dictionary<string, Type>? Lookup =
      typeof(TMessage).IsAbstract ? null : BuildTypeLookup([typeof(TMessage)]);
#pragma warning restore S2743
  }
}
#pragma warning restore RS0030
