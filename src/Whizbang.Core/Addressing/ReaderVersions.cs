// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Which version of each message a service reads (#3375), told as one more name among the types it keeps:
/// <c>&lt;message key&gt;@&lt;version&gt;</c>. Everything about a keep set then holds for it: a new version changes the set's hash
/// and so travels, a service whose instances differ lists each version, and what was left out to fit is not known.
/// </summary>
/// <docs>messaging/addressed-delivery#what-a-service-advertises</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/ReaderVersionsTests.cs</tests>
internal static class ReaderVersions {
  private const char AT = '@';

  /// <summary>The name that says a service reads <paramref name="version"/> of a message.</summary>
  public static string NameOf(string key, int version) => key + AT + version.ToString(CultureInfo.InvariantCulture);

  /// <summary>
  /// Whether a service that consumes one of <paramref name="contracts"/> may read an earlier version than this one sends. A
  /// service that says nothing reads version 1, as far as anyone knows.
  /// </summary>
  /// <param name="entries">What the services known here consume, this one's other instances included.</param>
  /// <param name="contracts">This build's messages that are past version 1, by type.</param>
  /// <param name="formerNames">The names this build's messages had: a service can still list one of those.</param>
  public static bool IsAnyBehind(
      IEnumerable<ConsumerDirectoryEntry> entries, IEnumerable<KeyValuePair<Type, MessageContract>> contracts,
      IReadOnlyList<RenamedMessageType>? formerNames = null) {
    var former = (formerNames ?? []).ToLookup(static r => r.CurrentName, static r => r.FormerNames, StringComparer.Ordinal);
    var sent = contracts.SelectMany(c => former[TypeNameFormatter.Format(c.Key)].SelectMany(static names => names).Append(TypeNameFormatter.Format(c.Key))
      .Select(name => (Name: name, c.Value.Key, c.Value.Version))).ToList();
    return sent.Count > 0 && entries.Where(static e => e.Kind == ConsumerDirectoryKinds.CONSUMED).Any(entry => _isBehind(entry, sent));
  }

  private static bool _isBehind(ConsumerDirectoryEntry entry, List<(string Name, string Key, int Version)> sent) {
    var lowest = _lowestOf(entry.Types);
    var types = entry.Types.Select(EventTypeMatchingHelper.NormalizeTypeName).ToHashSet(StringComparer.Ordinal);
    var namespaces = entry.Namespaces.Select(static n => n.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
    return sent.Exists(message => lowest.GetValueOrDefault(message.Key, 1) < message.Version
      && (types.Contains(message.Name) || (KeepSetEnumerator.NamespaceOf(message.Name) is { } space && namespaces.Contains(space))));
  }

  /// <summary>The name for the first version of the message <paramref name="name"/> says a version of, or null when it says none.</summary>
  public static string? AsTheFirst(string name) => _read(name) is { } said ? NameOf(said.Key, 1) : null;

  private static (string Key, int Version)? _read(string name) {
    var at = name.LastIndexOf(AT);
    return at > 0 && int.TryParse(name.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? (name[..at], version) : null;
  }

  // Several for one message come from instances on different versions. The lowest is what the service can be relied on for.
  private static Dictionary<string, int> _lowestOf(IEnumerable<string> names) {
    var lowest = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var (key, version) in names.Select(_read).OfType<(string Key, int Version)>()) {
      lowest[key] = Math.Min(version, lowest.GetValueOrDefault(key, version));
    }
    return lowest;
  }

  /// <summary>The versions this build reads of the messages it keeps, where past the first: a first version is what silence means.</summary>
  /// <param name="kept">The kept types' stored names.</param>
  public static IEnumerable<string> Of(IEnumerable<string> kept) => kept
    .Select(static name => StoredTypeResolver.TryResolve(name, out var type) ? MessageContracts.Registered.Of(type) : null)
    .OfType<MessageContract>().Where(static contract => contract.Version > 1).Select(static contract => NameOf(contract.Key, contract.Version));
}
