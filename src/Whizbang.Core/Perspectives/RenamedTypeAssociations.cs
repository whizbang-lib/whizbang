// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>A message type and the other names its messages are stored under.</summary>
/// <param name="CurrentName">The type's stored name now (<c>Ns.Type, Assembly</c>).</param>
/// <param name="FormerNames">
/// The names it had before it was renamed, those of the messages it represents (<c>[RepresentsMessage]</c>), and those another
/// service gave its message since (<see cref="LearnedMessageNames"/>), ordered.
/// </param>
/// <docs>fundamentals/identity/pinned-type-ledger</docs>
public sealed record RenamedMessageType(string CurrentName, IReadOnlyList<string> FormerNames);

/// <summary>
/// Adds each renamed message type's former names to the associations a start registers, on every driver. An association
/// names the type as it is stored, so without them a start after a rename removed the former name's association as an
/// orphan, deleted the perspective work still queued under it, and left events an older sender emits under it unqueued.
/// </summary>
/// <remarks>
/// A message a local type represents reaches it the same way: its name is one more this service has to subscribe to,
/// advertise, ask for and associate. Everything that does so for a former name asks here, and so does it for both.
/// </remarks>
/// <docs>fundamentals/identity/pinned-type-ledger</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RenamedTypeAssociationsTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MessageAssociationsHashSyncTests.cs:RenamedType_KeepsItsFormerNamesAssociation_AndTheWorkQueuedUnderItAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveAssociationTests.cs:Initializer_WhenAnAppliedEventIsRenamed_KeepsItsFormerNameAndTheWorkQueuedUnderItAsync</tests>
public static class RenamedTypeAssociations {
  private const string PERSPECTIVE_KIND = "perspective";

  /// <summary>
  /// The renamed messages of <paramref name="catalog"/>, and the local types that represent other services' messages. A name
  /// that is a living type's now is left out: its messages are that type's, and associating it here would hand them to the
  /// wrong handler.
  /// </summary>
  /// <param name="catalog">The application's message types, or null.</param>
  /// <returns>One entry per type with another name, ordered by name; empty when there is none.</returns>
  public static IReadOnlyList<RenamedMessageType> From(IMessageTypeCatalog? catalog) =>
    From(catalog, MessageRepresentations.Registered, learned: LearnedMessageNames.Registered);

  /// <summary>
  /// <see cref="From(IMessageTypeCatalog?)"/>, and the event types a converter turns into each type (#2837): a perspective
  /// that applies only what a converter makes is sent, and queued, what the converter reads.
  /// </summary>
  /// <param name="catalog">The application's message types, or null.</param>
  /// <param name="upcasters">The registered converters, or null.</param>
  /// <returns>One entry per type with another name, ordered by name; empty when there is none.</returns>
  public static IReadOnlyList<RenamedMessageType> From(IMessageTypeCatalog? catalog, MessageUpcasterPipeline? upcasters) =>
    From(catalog, MessageRepresentations.Registered, upcasters, LearnedMessageNames.Registered);

  /// <summary><see cref="From(IMessageTypeCatalog?, MessageUpcasterPipeline?)"/>, with the representations to read.</summary>
  /// <param name="catalog">The application's message types, or null.</param>
  /// <param name="representations">The local types that stand for other services' messages.</param>
  /// <param name="upcasters">The registered converters, or null.</param>
  /// <param name="learned">The names other services gave messages of this one, or null.</param>
  internal static IReadOnlyList<RenamedMessageType> From(
      IMessageTypeCatalog? catalog, MessageRepresentations representations, MessageUpcasterPipeline? upcasters = null,
      LearnedMessageNames? learned = null) {
    ArgumentNullException.ThrowIfNull(representations);
    var named = _named(catalog, representations, learned?.GetAll() ?? []);
    return upcasters is { HasTypeChanges: true } ? _withConverted(named, upcasters) : named;
  }

  // What a converter reads is added as it is, a living type's name included: its events are what the converter is there for.
  private static List<RenamedMessageType> _withConverted(List<RenamedMessageType> named, MessageUpcasterPipeline upcasters) {
    var others = named.ToDictionary(r => r.CurrentName, r => r.FormerNames, StringComparer.Ordinal);
    var converted = upcasters.ChangedTypes.Select(TypeNameFormatter.Format).ToDictionary(
      target => target,
      target => upcasters.ExtraInputTypeNamesFor([target]).SelectMany(source => others.GetValueOrDefault(source, []).Prepend(source)).ToList(),
      StringComparer.Ordinal);
    return [.. others.Keys.Union(converted.Keys, StringComparer.Ordinal)
      .Select(name => new RenamedMessageType(name, [.. others.GetValueOrDefault(name, []).Concat(converted.GetValueOrDefault(name, []))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)]))
      .OrderBy(r => r.CurrentName, StringComparer.Ordinal)];
  }

  private static List<RenamedMessageType> _named(
      IMessageTypeCatalog? catalog, MessageRepresentations representations, IReadOnlyCollection<KeyValuePair<string, Type>> learned) {
    List<MessageTypeCatalogEntry> messages = catalog is { IsAvailable: true }
      ? [.. catalog.GetAll().Where(e => !string.Equals(e.Kind, PERSPECTIVE_KIND, StringComparison.Ordinal))]
      : [];
    if (representations.IsEmpty && learned.Count == 0 && messages.TrueForAll(e => e.FormerNames.Count == 0)) {
      return [];
    }
    var living = messages.Select(e => TypeNameFormatter.Format(e.Type)).ToHashSet(StringComparer.Ordinal);
    var former = messages.SelectMany(e => e.FormerNames.Where(n => !string.IsNullOrWhiteSpace(n))
      .Select(n => (e.Type, Name: TypeNameFormatter.FormatFormerName(e.Type, n))));
    // One this service has a type for is read as that type, so it is no stand-in's.
    var represented = representations.GetAll().Where(static r => !StoredTypeResolver.TryResolve(r.Message, out _)).Select(static r => (r.Type, Name: r.Message));
    return [.. former.Concat(represented).Concat(learned.Select(static l => (Type: l.Value, Name: l.Key)))
      .GroupBy(e => TypeNameFormatter.Format(e.Type), StringComparer.Ordinal)
      .Select(g => new RenamedMessageType(g.Key, [.. g.Select(e => e.Name)
        .Where(n => !living.Contains(n))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)]))
      .Where(r => r.FormerNames.Count > 0)
      .OrderBy(r => r.CurrentName, StringComparer.Ordinal)];
  }

  /// <summary>
  /// <paramref name="associationsJson"/> with a copy of each entry that names a renamed type, under each of its former
  /// names. An entry already present is not repeated: the registration refuses the same row twice in one call.
  /// </summary>
  /// <param name="associationsJson">The JSON array a start registers.</param>
  /// <param name="renamed">The renamed types (<see cref="From"/>), or null.</param>
  /// <returns>The array to register; the same string when no entry names a renamed type.</returns>
  public static string WithFormerNames(string associationsJson, IReadOnlyList<RenamedMessageType>? renamed) {
    ArgumentNullException.ThrowIfNull(associationsJson);
    if (renamed is not { Count: > 0 }) {
      return associationsJson;
    }
    var formerNames = renamed.ToDictionary(r => r.CurrentName, r => r.FormerNames, StringComparer.Ordinal);
    using var document = JsonDocument.Parse(associationsJson);
    var entries = document.RootElement.EnumerateArray().Select(_read).ToList();
    var present = entries.ToHashSet();
    var added = new StringBuilder();
    foreach (var entry in entries) {
      if (!formerNames.TryGetValue(EventTypeMatchingHelper.NormalizeTypeName(entry.MessageType), out var names)) {
        continue;
      }
      foreach (var former in names.Select(n => entry with { MessageType = n }).Where(present.Add)) {
        _append(added, former);
      }
    }
    return added.Length == 0 ? associationsJson : added.Insert(0, associationsJson.TrimEnd()[..^1]).Append(']').ToString();
  }

  /// <summary>
  /// <paramref name="associationsHash"/> covering the renamed types, so a start whose ledger gained a former name
  /// registers again. Unchanged when nothing was renamed, and empty when it is empty (no associations step).
  /// </summary>
  /// <param name="associationsHash">The hash of the associations as the build declares them.</param>
  /// <param name="renamed">The renamed types (<see cref="From"/>), or null.</param>
  /// <returns>The hash the step records and compares.</returns>
  public static string HashWithFormerNames(string associationsHash, IReadOnlyList<RenamedMessageType>? renamed) {
    ArgumentNullException.ThrowIfNull(associationsHash);
    if (associationsHash.Length == 0 || renamed is not { Count: > 0 }) {
      return associationsHash;
    }
    var canonical = new StringBuilder(associationsHash).Append("\nrenamed:");
    foreach (var type in renamed) {
      canonical.Append('\n').Append(type.CurrentName).Append('|').AppendJoin('|', type.FormerNames);
    }
    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
  }

  private static Entry _read(JsonElement entry) => new(
    entry.GetProperty("MessageType").GetString()!,
    entry.GetProperty("AssociationType").GetString()!,
    entry.GetProperty("TargetName").GetString()!,
    entry.GetProperty("ServiceName").GetString()!);

  // Each follows the entry it copies, so there is always one before it.
  private static void _append(StringBuilder json, Entry entry) =>
    json.Append(",{\"MessageType\":\"").Append(JsonEncodedText.Encode(entry.MessageType))
      .Append("\",\"AssociationType\":\"").Append(JsonEncodedText.Encode(entry.AssociationType))
      .Append("\",\"TargetName\":\"").Append(JsonEncodedText.Encode(entry.TargetName))
      .Append("\",\"ServiceName\":\"").Append(JsonEncodedText.Encode(entry.ServiceName)).Append("\"}");

  private sealed record Entry(string MessageType, string AssociationType, string TargetName, string ServiceName);
}
