// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Temporal;

/// <summary>
/// The event types of schedules by their pinned id (#3282). A schedule stores its type's name, which a rename leaves
/// behind, and its pinned id, which outlives it. Both come from the message type catalog, which carries each type's
/// <c>[PinnedId]</c> and the former names its pinned-type ledger records: what the type registry's reconcile and the
/// receive path resolve a renamed type by.
/// </summary>
/// <remarks>The catalog is read once, on first use: it is complete only once every assembly's initializer has run.</remarks>
/// <docs>fundamentals/temporal/temporal-engine#an-event-type-that-is-renamed</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/ScheduledTypeNamesTests.cs</tests>
internal sealed class ScheduledTypeNames(IMessageTypeCatalog? catalog) {
  private readonly Lazy<(Dictionary<string, Guid> ByName, string? CurrentNames)> _types = new(() => _read(catalog));

  /// <summary>The pinned id of the type stored under <paramref name="eventType"/>, its current name or a former one, or <c>null</c>.</summary>
  internal Guid? PinnedIdOf(string eventType) =>
    EventFlagsDeriver.ToClrTypeName(eventType) is { } name && _types.Value.ByName.TryGetValue(name, out var pinnedId) ? pinnedId : null;

  /// <summary>
  /// The current stored names of the renamed pinned types, as a JSON object by pinned id: what the claim is told, so an
  /// occurrence fires under the name this release delivers. <c>null</c> when no type was renamed.
  /// </summary>
  internal string? CurrentNamesJson => _types.Value.CurrentNames;

  private static (Dictionary<string, Guid>, string?) _read(IMessageTypeCatalog? catalog) {
    var byName = new Dictionary<string, Guid>(StringComparer.Ordinal);
    var renamed = new JsonObject();
    var entries = catalog?.GetAll() ?? [];
    var living = entries.Select(static e => e.ClrTypeName).ToHashSet(StringComparer.Ordinal);
    foreach (var entry in entries) {
      if (!Guid.TryParse(entry.PinnedId, out var pinnedId)) {
        continue;
      }
      byName[entry.ClrTypeName] = pinnedId;
      // A former name another living type has taken over is that type's, pinned or not.
      foreach (var former in entry.FormerClrTypeNames().Where(former => !living.Contains(former))) {
        byName[former] = pinnedId;
      }
      if (entry.FormerNames.Count > 0) {
        renamed[pinnedId.ToString("D")] = TypeNameFormatter.Format(entry.Type);
      }
    }
    return (byName, renamed.Count == 0 ? null : renamed.ToJsonString());
  }
}
