// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;

namespace Whizbang.Core.Serialization;

/// <summary>
/// The JSON names a message's members had in earlier versions of it (<c>[InVersions(Through = n, Name = "Old")]</c>), for
/// whoever reads a payload by name without reading the message: its key, its subjects, the members a stand-in requires. The
/// generated reader takes a member under each of these names itself. Generated code registers them when its assembly loads.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Tests/Serialization/FormerMemberNamesTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/FormerMemberNameReadTests.cs</tests>
public static class FormerMemberNames {
  private static readonly ConcurrentDictionary<(Type Type, string Name), string[]> _names = new();

  /// <summary>Whether any type here has a renamed member.</summary>
  internal static bool IsAny => !_names.IsEmpty;

  /// <summary>Whether <paramref name="jsonName"/> is a name some member of <paramref name="type"/> had, and not a member's now.</summary>
  /// <param name="type">The type.</param>
  /// <param name="jsonName">The name in JSON.</param>
  internal static bool IsFormer(Type type, string jsonName) =>
    _names.Any(renamed => renamed.Key.Type == type && renamed.Value.Contains(jsonName, StringComparer.Ordinal));

  /// <summary>
  /// Registers the names a member had, replacing any registered before: each context that registers a type derives them from
  /// the same declaration.
  /// </summary>
  /// <param name="type">The type.</param>
  /// <param name="name">The member's JSON name.</param>
  /// <param name="formerNames">The JSON names it had, oldest first.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register(Type type, string name, params string[] formerNames) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentNullException.ThrowIfNull(formerNames);
    _names[(type, name)] = [.. formerNames];
  }

  /// <summary>The value of a member of <paramref name="type"/> in <paramref name="payload"/>, under its name or one it had.</summary>
  /// <param name="type">The type the payload is read as.</param>
  /// <param name="payload">The payload.</param>
  /// <param name="name">The member's JSON name now.</param>
  /// <param name="value">The value, when this returns true. Its own name's, when the payload has both.</param>
  /// <returns>False when the payload is no object, or has the member under no name.</returns>
  internal static bool TryGetProperty(Type type, JsonElement payload, string name, out JsonElement value) {
    value = default;
    if (payload.ValueKind != JsonValueKind.Object) {
      return false;
    }
    if (payload.TryGetProperty(name, out value)) {
      return true;
    }
    if (!_names.IsEmpty && _names.TryGetValue((type, name), out var formerNames)) {
      foreach (var former in formerNames) {
        if (payload.TryGetProperty(former, out value)) {
          return true;
        }
      }
    }
    return false;
  }
}
