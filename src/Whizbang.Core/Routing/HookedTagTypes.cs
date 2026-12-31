// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Routing;

/// <summary>
/// Whether a message type carries a tag this host has a hook for, wherever the tag was declared (#2835). A host that
/// acts on a tag consumes the events carrying it, so the receive boundary keeps them and the excluded-event-types check
/// refuses to exclude them: both ask this one question.
/// </summary>
/// <docs>fundamentals/dispatcher/routing#excluded-event-types</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/ExcludedEventTypeTagHookTests.cs</tests>
internal static class HookedTagTypes {
  /// <summary>
  /// The tag attributes this host has hooks for, from its core options; empty without them. The receive gate and the
  /// excluded-event-types check both read the host's hooks through this one place (#2854), so they cannot disagree.
  /// </summary>
  /// <param name="coreOptions">The host's core options, or null when none are registered.</param>
  /// <returns>The hooked tag attribute types.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/ExcludedEventTypeTagHookTests.cs:DefaultDiscardPolicy_AndExcludedEventTypeCheck_AgreeOnWhatATagHookKeepsAsync</tests>
  internal static HashSet<Type> AttributesOf(Configuration.WhizbangCoreOptions? coreOptions) =>
    coreOptions?.Tags.HookRegistrations.Select(hook => hook.AttributeType).ToHashSet() ?? [];

  /// <summary>True when <paramref name="payloadTypeName"/> carries a tag whose attribute is in <paramref name="hookedTagAttributes"/>.</summary>
  /// <param name="payloadTypeName">The payload type name, in any form <see cref="EventTypeMatchingHelper"/> compares.</param>
  /// <param name="hookedTagAttributes">The tag attribute types this host has hooks for.</param>
  /// <returns>True when this host acts on a tag the type carries.</returns>
  internal static bool IsHookedTagType(string payloadTypeName, IReadOnlySet<Type> hookedTagAttributes) {
    if (hookedTagAttributes.Count == 0) {
      return false;
    }
    var payload = EventTypeMatchingHelper.ExtractInnerPayloadTypeName(payloadTypeName);
    var hookedTypes = Tags.MessageTagRegistry.GetAllTags()
      .Where(tag => hookedTagAttributes.Contains(tag.AttributeType))
      .Select(tag => tag.MessageType);
    return EventTypeMatchingHelper.IsEventType(payload, hookedTypes)
      || StoredTypeResolver.StandInsOf(payload).Any(standIn => hookedTypes.Contains(standIn.Type));
  }
}
