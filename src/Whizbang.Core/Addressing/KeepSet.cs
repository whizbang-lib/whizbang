// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Addressing;

/// <summary>
/// What one instance keeps at the receive boundary (#2847): the payload types its receive gate keeps, in the normalized
/// wire form, and the namespaces it absorbs whole. Normalized, deduplicated and sorted on creation, so every instance
/// of one release computes the same <see cref="Fingerprint"/> and shares one stored row.
/// </summary>
/// <docs>messaging/addressed-delivery#what-a-service-advertises</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/KeepSetTests.cs</tests>
public sealed class KeepSet {
  private KeepSet(IReadOnlyList<string> types, IReadOnlyList<string> namespaces) {
    Types = types;
    Namespaces = namespaces;
    Fingerprint = _fingerprint(types, namespaces);
  }

  /// <summary>The set that keeps nothing.</summary>
  public static KeepSet Empty { get; } = new([], []);

  /// <summary>The kept payload types, wire form (<c>Namespace.Type, Assembly</c>), in ordinal order.</summary>
  public IReadOnlyList<string> Types { get; }

  /// <summary>The absorbed namespaces, lowercase, in ordinal order: every type in one is kept.</summary>
  public IReadOnlyList<string> Namespaces { get; }

  /// <summary>A 128-bit hex digest of the set, the key instances of one release share.</summary>
  public string Fingerprint { get; }

  /// <summary>Creates a set, normalizing type names (version details dropped) and namespaces (lowercase), dropping
  /// blanks and duplicates.</summary>
  /// <param name="types">The kept type names, in any assembly-qualified form.</param>
  /// <param name="namespaces">The absorbed namespaces.</param>
  /// <returns>The set.</returns>
  public static KeepSet Create(IEnumerable<string> types, IEnumerable<string> namespaces) {
    ArgumentNullException.ThrowIfNull(types);
    ArgumentNullException.ThrowIfNull(namespaces);
    return new KeepSet(
      [.. types.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => EventTypeMatchingHelper.NormalizeTypeName(t.Trim()))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
      [.. namespaces.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim().ToLowerInvariant())
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
  }

  private static string _fingerprint(IReadOnlyList<string> types, IReadOnlyList<string> namespaces) {
    var builder = new StringBuilder();
    foreach (var type in types) {
      builder.Append("t:").Append(type).Append('\n');
    }
    foreach (var ns in namespaces) {
      builder.Append("n:").Append(ns).Append('\n');
    }
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
    return Convert.ToHexStringLower(hash, 0, 16);
  }
}

/// <summary>Everything the receive gate keeps by, for <see cref="KeepSetEnumerator.Enumerate"/>.</summary>
/// <param name="Catalog">Every message type the application declares.</param>
/// <param name="Registry">The compile-time consumer registry, when there is one.</param>
/// <param name="RuntimeRegistry">The runtime receptor registry.</param>
/// <param name="MarkerResolver">Recognizes composites, when there is one.</param>
/// <param name="DiscardPolicy">The shared discard policy (absorbed namespaces, tag hooks, retired types), when there is one.</param>
/// <param name="AbsorbedNamespaces">The absorbed namespaces.</param>
/// <param name="RuntimeEventSubscriptions">The event types subscribed at run time.</param>
internal sealed record KeepSetSources(
  IMessageTypeCatalog Catalog,
  IConsumerRegistry? Registry,
  IReceptorRegistry RuntimeRegistry,
  IEventMarkerResolver? MarkerResolver,
  IMessageDiscardPolicy? DiscardPolicy,
  IReadOnlySet<string> AbsorbedNamespaces,
  IReadOnlyList<Type> RuntimeEventSubscriptions);

/// <summary>
/// The one function that turns the receive gate into an advertised set (#2847, C1): every candidate type the
/// application can name is asked of <see cref="ReceiveConsumerGate.Keeps"/>, so the gate and the advertisement cannot
/// disagree.
/// </summary>
/// <remarks>
/// <para>
/// Candidates are the consumer registry's consumed list, the catalog, the runtime receptor registry's types, the tag
/// registry's tagged types and the runtime event subscriptions. Three deliberate differences from the gate, each toward
/// over-delivery: a type in an absorbed namespace is advertised by its namespace; a runtime event subscription is
/// advertised before a receptor for it registers; and framework traffic (the reserved <c>whizbang.core</c> namespace)
/// is never advertised, because a publisher always broadcasts it.
/// </para>
/// </remarks>
/// <docs>messaging/addressed-delivery#what-a-service-advertises</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/KeepSetTests.cs:KeepSet_EveryCatalogType_AdvertisedIffTheGateKeepsItAsync</tests>
internal static class KeepSetEnumerator {
  internal static KeepSet Enumerate(KeepSetSources sources) {
    ArgumentNullException.ThrowIfNull(sources);
    var absorbed = new HashSet<string>(sources.AbsorbedNamespaces.Select(n => n.ToLowerInvariant()), StringComparer.Ordinal);
    var subscribed = new HashSet<string>(sources.RuntimeEventSubscriptions.Select(TypeNameFormatter.Format), StringComparer.Ordinal);

    var candidates = new HashSet<string>(StringComparer.Ordinal);
    candidates.UnionWith(sources.Registry?.GetConsumedMessages().Select(c => c.TypeName) ?? []);
    candidates.UnionWith(sources.Catalog.GetAll().Select(e => TypeNameFormatter.Format(e.Type)));
    candidates.UnionWith(sources.RuntimeRegistry.GetRuntimeMessageTypes().Select(TypeNameFormatter.Format));
    candidates.UnionWith(Whizbang.Core.Tags.MessageTagRegistry.GetAllTags().Select(t => TypeNameFormatter.Format(t.MessageType)));
    candidates.UnionWith(subscribed);

    // A sender not yet released since a rename publishes the former name, and sends only to who advertises it.
    var formerNames = Whizbang.Core.Perspectives.RenamedTypeAssociations.From(sources.Catalog)
      .ToDictionary(r => r.CurrentName, r => r.FormerNames, StringComparer.Ordinal);

    var types = new List<string>();
    var kept = new List<string>();
    foreach (var candidate in candidates.Select(EventTypeMatchingHelper.NormalizeTypeName)) {
      if (ReceiveConsumerGate.IsFrameworkMessage(EnvelopeTypeNameHelper.Format(candidate))) {
        continue;
      }
      if (!subscribed.Contains(candidate)
          && !ReceiveConsumerGate.Keeps(candidate, sources.Registry, sources.RuntimeRegistry, sources.MarkerResolver, sources.DiscardPolicy)) {
        continue;
      }
      kept.Add(candidate);
      // A type in an absorbed namespace is advertised by its namespace. Each name is judged by its own.
      types.AddRange(formerNames.GetValueOrDefault(candidate, []).Append(candidate)
        .Where(name => NamespaceOf(name) is not { } ns || !absorbed.Contains(ns)));
    }
    return KeepSet.Create(types.Concat(ReaderVersions.Of(kept)), absorbed);
  }

  /// <summary>The lowercase namespace of a payload type, derived as the discard policy derives it for an absorbed
  /// namespace, so the advertisement and the gate agree.</summary>
  /// <param name="payloadTypeName">The payload type name.</param>
  /// <returns>The namespace, or null.</returns>
  internal static string? NamespaceOf(string payloadTypeName) => TypeNameFormatter.GetPayloadNamespace(payloadTypeName)?.ToLowerInvariant();
}
