// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Whizbang.Core.Registry;

namespace Whizbang.Core.Tags;

/// <summary>
/// Registry for message tag contributions from multiple assemblies.
/// Each assembly registers its generated tag registry via [ModuleInitializer].
/// </summary>
/// <remarks>
/// <para>
/// This is a convenience wrapper around <see cref="AssemblyRegistry{T}"/> for <see cref="IMessageTagRegistry"/>
/// that queries all registered registries to find tags for a message type.
/// </para>
/// <para>
/// <strong>How it works:</strong>
/// <list type="number">
/// <item>Assembly loads → [ModuleInitializer] runs → registers its IMessageTagRegistry (priority 100)</item>
/// <item>MessageTagProcessor.ProcessTagsAsync() → calls GetTagsFor() → queries all registries</item>
/// <item>First registry with matching tags returns them</item>
/// </list>
/// </para>
/// </remarks>
/// <docs>fundamentals/messages/message-tags#registry</docs>
/// <tests>Whizbang.Core.Tests/Tags/MessageTagRegistryTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorTests.cs:ProcessTagsAsync_WithNoHookResolver_ReturnsEarlyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorTests.cs:ProcessTagsAsync_WithMatchingTag_InvokesHookAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/TagHookStageFilteringAndScopeTests.cs:ProcessTagsAsync_HookRegisteredAtPostAllPerspectives_FiresAtPostAllPerspectivesDetachedAsync</tests>
public static class MessageTagRegistry {
  /// <summary>
  /// Register a tag registry. Called from [ModuleInitializer] in generated code.
  /// </summary>
  /// <param name="registry">The registry to register</param>
  /// <param name="priority">Lower = tried first. Use 100 for contracts, 1000 for services.</param>
  public static void Register(IMessageTagRegistry registry, int priority = 1000) {
    AssemblyRegistry<IMessageTagRegistry>.Register(registry, priority);
  }

  /// <summary>
  /// Get all tags for a message type by querying all registered registries.
  /// Returns tags from all registries that have matching entries.
  /// </summary>
  /// <param name="messageType">The message type to look up.</param>
  /// <returns>All tag registrations for the message type across all registries.</returns>
  public static IEnumerable<MessageTagRegistration> GetTagsFor(Type messageType) {
    foreach (var registry in AssemblyRegistry<IMessageTagRegistry>.GetOrderedContributions()) {
      foreach (var tag in registry.GetTagsFor(messageType)) {
        yield return tag;
      }
    }
  }

  /// <summary>
  /// Enumerates every tag registration across all registered registries. The surface startup
  /// validation of tag policies rides (see <c>TagPolicyValidator</c>).
  /// </summary>
  /// <returns>All tag registrations from every registered registry.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagRegistryGetAllTagsTests.cs:GetAllTags_StaticAggregate_IncludesGeneratedRegistrationsFromThisAssemblyAsync</tests>
  public static IEnumerable<MessageTagRegistration> GetAllTags() {
    foreach (var registry in AssemblyRegistry<IMessageTagRegistry>.GetOrderedContributions()) {
      foreach (var tag in registry.GetAllTags()) {
        yield return tag;
      }
    }
  }

  /// <summary>
  /// Count of registered tag registries (for diagnostics/testing).
  /// </summary>
  public static int Count => AssemblyRegistry<IMessageTagRegistry>.Count;

  private sealed record HasTagsSnapshot(int Generation, ConcurrentDictionary<Type, bool> Cache);
  private static volatile HasTagsSnapshot? _hasTagsSnapshot;
  private static readonly Lock _hasTagsLock = new();

  /// <summary>
  /// Returns whether any tag registration exists for <paramref name="messageType"/> across all registered registries.
  /// </summary>
  /// <remarks>
  /// Cached per message type against <see cref="AssemblyRegistry{IMessageTagRegistry}"/>'s registration generation so
  /// repeated lookups on the dispatcher's fast path allocate nothing while dynamic registrations in tests or lazy
  /// assembly loads invalidate the cache automatically.
  /// </remarks>
  /// <param name="messageType">The message type to check.</param>
  /// <returns><c>true</c> if at least one tag registration targets <paramref name="messageType"/>; otherwise <c>false</c>.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherLocalInvokeGeneratedStreamAllocationTests.cs</tests>
  public static bool HasTagsFor(Type messageType) {
    ArgumentNullException.ThrowIfNull(messageType);
    var generation = AssemblyRegistry<IMessageTagRegistry>.Generation;
    var snapshot = _hasTagsSnapshot;
    if (snapshot is null || snapshot.Generation != generation) {
      lock (_hasTagsLock) {
        snapshot = new HasTagsSnapshot(AssemblyRegistry<IMessageTagRegistry>.Generation, new ConcurrentDictionary<Type, bool>());
        _hasTagsSnapshot = snapshot;
      }
    }
    if (snapshot.Cache.TryGetValue(messageType, out var hasTags)) {
      return hasTags;
    }
    var computed = GetTagsFor(messageType).Any();
    snapshot.Cache.TryAdd(messageType, computed);
    return computed;
  }
}
