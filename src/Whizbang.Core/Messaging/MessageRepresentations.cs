// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;

namespace Whizbang.Core.Messaging;

/// <summary>A local type that stands for another service's message.</summary>
/// <param name="Message">The name the message is sent and stored under, <c>Namespace.Type, Assembly</c>.</param>
/// <param name="Version">The version the type reads, or 0 for any no other type claims.</param>
/// <param name="Type">The local type.</param>
/// <param name="RequiredMembers">The JSON names a payload has to hold to be read as it.</param>
/// <param name="UnprotectedMembers">The JSON names of the members it doesn't protect, which can't take a value its sender sealed.</param>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
public sealed record MessageRepresentation(string Message, int Version, Type Type, IReadOnlyList<string> RequiredMembers, IReadOnlyList<string> UnprotectedMembers) {
  /// <summary>The message's full type name, which it is read by whichever assembly sent it.</summary>
  public string FullName { get; } = MessageRepresentations.FullNameOf(Message);
}

/// <summary>
/// The local types that stand for other services' messages (<c>[RepresentsMessage]</c>), registered by generated code when
/// their assembly loads. No reflection and no assembly scan.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageRepresentationsTests.cs</tests>
public sealed class MessageRepresentations {
  /// <summary>The table generated code registers in, and every reader asks.</summary>
  public static MessageRepresentations Registered { get; } = new();

  private readonly Lock _gate = new();
  private readonly HashSet<(string Message, int Version, Type Type)> _known = [];
  private readonly List<MessageRepresentation> _all = [];

  // What a reader asks: rebuilt on the first question after a registration, which happens only while assemblies load.
  private FrozenDictionary<string, MessageRepresentation[]>? _byMessage = FrozenDictionary<string, MessageRepresentation[]>.Empty;

  /// <summary>Whether there are none, which most services never change.</summary>
  public bool IsEmpty { get; private set; } = true;

  /// <summary>Every representation, one for each name a message is sent under.</summary>
  public IReadOnlyList<MessageRepresentation> All {
    get {
      lock (_gate) {
        return [.. _all];
      }
    }
  }

  /// <summary>Two types for one message and version, each described; the host doesn't start while there are any.</summary>
  public IReadOnlyList<string> Conflicts {
    get {
      lock (_gate) {
        return [.. _all.GroupBy(static r => (r.FullName, r.Version)).Where(static same => same.DistinctBy(static r => r.Type).Skip(1).Any())
          .OrderBy(static same => same.Key.FullName, StringComparer.Ordinal).ThenBy(static same => same.Key.Version)
          .Select(static same => string.Join(" and ", same.DistinctBy(static r => r.Type).Select(static r => $"'{TypeNameFormatter.Format(r.Type)}'"))
            + $" represent {_named(same.Key.Version)} of message '{same.Key.FullName}'. Keep one of them, or give them different versions.")];
      }
    }
  }

  /// <summary>Registers a representation. Called by generated code; registering the same one again changes nothing.</summary>
  /// <param name="representation">The representation.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void Register(MessageRepresentation representation) {
    ArgumentNullException.ThrowIfNull(representation);
    lock (_gate) {
      if (_known.Add((representation.Message, representation.Version, representation.Type))) {
        _all.Add(representation);
        Volatile.Write(ref _byMessage, null);
        IsEmpty = false;
      }
    }
  }

  /// <summary>
  /// The types that stand for the message <paramref name="storedName"/> names, the newest version first and one for any
  /// version last. Empty for a message nothing represents.
  /// </summary>
  /// <param name="storedName">The name as stored or sent, with its assembly or without.</param>
  public IReadOnlyList<MessageRepresentation> Of(string storedName) {
    ArgumentNullException.ThrowIfNull(storedName);
    if (IsEmpty || storedName.Length == 0) {
      return [];
    }
    return (Volatile.Read(ref _byMessage) ?? _freeze()).TryGetValue(FullNameOf(storedName), out var found) ? found : [];
  }

  internal static string FullNameOf(string storedName) =>
    EventTypeMatchingHelper.ExtractTypeFullName(EventTypeMatchingHelper.NormalizeTypeName(storedName));

  // Rebuilt under the gate, so it holds every registration made before it; one made after it drops it again.
  private FrozenDictionary<string, MessageRepresentation[]> _freeze() {
    lock (_gate) {
      var byMessage = _all.GroupBy(static r => r.FullName, StringComparer.Ordinal)
        // One type for the same message from two assemblies is asked once.
        .ToFrozenDictionary(static g => g.Key, static g => g.DistinctBy(static r => (r.Type, r.Version)).OrderByDescending(static r => r.Version).ToArray(), StringComparer.Ordinal);
      Volatile.Write(ref _byMessage, byMessage);
      return byMessage;
    }
  }

  private static string _named(int version) => version == 0 ? "any version" : "version " + version.ToString(CultureInfo.InvariantCulture);
}
