// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Core.Messaging;

/// <summary>
/// One assembly's contribution to the receptor / lifecycle / consumer registry. Each
/// consuming assembly's source generator emits a <c>[ModuleInitializer]</c>-decorated
/// method that creates one of these and registers it with
/// <see cref="Registry.AssemblyRegistry{T}"/>. The aggregating
/// <see cref="Whizbang.Core.Generated.WhizbangReceptorRegistryQuery"/> static reads the
/// merged set of contributions across all loaded assemblies.
/// </summary>
/// <remarks>
/// Slice 1 of plans/pump-then-process.md (revised 2026-05-06 — see
/// <see cref="Whizbang.Core.Generated.WhizbangReceptorRegistryQuery"/> for the
/// production-bug history that motivated the AssemblyRegistry-based redesign).
/// </remarks>
/// <docs>extending/internals/receptor-registry-query</docs>
public sealed class ReceptorRegistryContribution {
  /// <summary>Message types whose handler / lifecycle receptor / perspective / tag-attribute
  /// is registered in this assembly.</summary>
  public required IReadOnlyCollection<string> AnyConsumerTypes { get; init; }

  /// <summary>Message types with at least one direct inbox handler
  /// (<c>IReceptor&lt;T&gt;</c> without a <c>FireAt</c> attribute) in this assembly.</summary>
  public required IReadOnlyCollection<string> InboxHandlerTypes { get; init; }

  /// <summary>Per-stage receptor message types registered in this assembly. Keyed by
  /// the lifecycle stage; values are the message types with at least one
  /// <c>[FireAt(stage)]</c> receptor.</summary>
  public required IReadOnlyDictionary<LifecycleStage, IReadOnlyCollection<string>> StageTypes { get; init; }

  /// <summary>
  /// Enumeration of every receptor-handled message type in this assembly —
  /// (type name, contract namespace, kind) — for the routing seam (topology arc phase 3).
  /// NOT <c>required</c>: contributions built by older generator output or hand-built in
  /// tests keep compiling and simply contribute no handled-message metadata.
  /// </summary>
  public IReadOnlyList<HandledMessageInfo> HandledMessages { get; init; } = [];

  /// <summary>
  /// Every message type this assembly consumes (the <see cref="AnyConsumerTypes"/> set), in the assembly-qualified
  /// wire form with whether each is an event. NOT <c>required</c>: contributions built by older generator output or
  /// hand-built in tests keep compiling and enumerate nothing.
  /// </summary>
  /// <docs>extending/internals/receptor-registry-query#what-a-service-consumes</docs>
  public IReadOnlyList<ConsumedMessageInfo> ConsumedMessages { get; init; } = [];

  /// <summary>
  /// The collective event types a <c>[CollectiveApplyFor]</c> handler in this assembly applies, in the
  /// assembly-qualified wire form the event store's <c>event_type</c> holds. Null (the default) for a contribution an
  /// older generator built, or one built by hand: such an assembly may hold handlers nobody can see, so the merged
  /// answer is then unknown rather than missing them (#2145).
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#only-handled-types-are-queued</docs>
  public IReadOnlyCollection<string>? HandledCollectiveEventTypes { get; init; }

  /// <summary>
  /// The message types this assembly's receptors write, in the assembly-qualified wire form: every command and event a
  /// receptor returns, unwrapped the way the cascade unwraps a response (#2900). Null (the default) for a contribution an
  /// older generator built, or one built by hand: such an assembly may write types nobody can see, so the merged answer is
  /// then unknown rather than missing them.
  /// </summary>
  /// <docs>extending/internals/receptor-registry-query#what-a-service-writes</docs>
  public IReadOnlyCollection<string>? WrittenMessageTypes { get; init; }

  /// <summary>
  /// The assembly that declared these receptors, so a host's view counts only its own service's (#2243).
  /// <see langword="null"/> for a contribution built without one, which every host counts.
  /// </summary>
  public string? AssemblyName { get; init; }
}
