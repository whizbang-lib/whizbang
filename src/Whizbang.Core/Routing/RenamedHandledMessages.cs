// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Routing;

/// <summary>
/// Adds the former names of each handled message a rename moved to the handled messages the inbox subscriptions are
/// derived from. A command is sent to the inbox of its namespace, so a sender not yet released since the rename still
/// sends to the former one, where nothing would receive it. A command a local type represents is added the same way.
/// </summary>
/// <docs>fundamentals/identity/pinned-type-ledger#what-a-rename-keeps</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/CommandSubscriptionFormerNamespaceTests.cs</tests>
internal static class RenamedHandledMessages {
  /// <summary><paramref name="handled"/>, with each renamed message also listed under its former names.</summary>
  /// <param name="handled">What this service handles, by current name.</param>
  /// <param name="catalog">The application's message types with their former names, or null.</param>
  /// <returns>The same list when nothing handled was renamed.</returns>
  internal static IReadOnlyList<HandledMessageInfo> WithFormerNames(
      IReadOnlyList<HandledMessageInfo> handled, IMessageTypeCatalog? catalog) {
    var renamed = RenamedTypeAssociations.From(catalog);
    if (renamed.Count == 0) {
      return handled;
    }
    var formerNames = renamed.ToDictionary(
      type => WhizbangReceptorRegistryQuery.NormalizeTypeName(type.CurrentName), type => type.FormerNames, StringComparer.Ordinal);
    return [.. handled, .. handled.SelectMany(message => formerNames.GetValueOrDefault(message.MessageTypeName, [])
      .Select(former => message with {
        MessageTypeName = WhizbangReceptorRegistryQuery.NormalizeTypeName(former),
        ContractNamespace = TypeNameFormatter.GetNamespace(former)?.ToLowerInvariant() ?? string.Empty,
      }))];
  }
}
