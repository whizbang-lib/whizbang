// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Zero-reflection registry for perspective runner lookup (AOT-compatible).
/// Implemented by source-generated PerspectiveRunnerRegistry in {AssemblyName}.Generated namespace.
/// Also provides event types for polymorphic event deserialization in lifecycle receptors.
/// </summary>
/// <docs>fundamentals/perspectives/registry</docs>
public interface IPerspectiveRunnerRegistry : IEventTypeProvider {
  /// <summary>
  /// Gets a perspective runner by perspective type name (zero reflection).
  /// Returns null if no runner found for the given perspective name.
  /// </summary>
  /// <param name="perspectiveName">Simple name of the perspective class (e.g., "InventoryLevelsPerspective")</param>
  /// <param name="serviceProvider">Service provider to resolve runner dependencies</param>
  /// <returns>IPerspectiveRunner instance or null if not found</returns>
  IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider);

  /// <summary>
  /// Gets information about all registered perspectives (zero reflection).
  /// Useful for diagnostic messages when runner lookup fails.
  /// </summary>
  /// <returns>Collection of registered perspective information with type details</returns>
  IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives();

  /// <summary>
  /// Gets the set of lifecycle stages that have at least one registered receptor.
  /// Used by PerspectiveWorker to skip invocations for stages with no receptors,
  /// avoiding unnecessary DI resolution, context creation, and InvokeAsync calls.
  /// </summary>
  /// <remarks>
  /// The set is computed at compile time by the source generator and is immutable.
  /// An empty set means no lifecycle receptors exist — all invocations can be skipped.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker</docs>
  IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; }
}

/// <summary>
/// Information about a registered perspective for diagnostic purposes.
/// </summary>
/// <param name="ClrTypeName">CLR format type name used for lookup (e.g., "MyApp.Perspectives.OrderPerspective" or "MyApp.Parent+Nested")</param>
/// <param name="FullyQualifiedName">Fully qualified type name for code generation (e.g., "global::MyApp.Perspectives.OrderPerspective")</param>
/// <param name="ModelType">Fully qualified model type (e.g., "global::MyApp.Models.OrderModel")</param>
/// <param name="EventTypes">Fully qualified event types handled by this perspective</param>
public sealed record PerspectiveRegistrationInfo(
    string ClrTypeName,
    string FullyQualifiedName,
    string ModelType,
    IReadOnlyList<string> EventTypes
) {
  /// <summary>
  /// Whether the perspective carries <c>[DangerouslyAllowMixedEphemeralAndSourcedEvents]</c>: it applies ephemeral and
  /// Sourced events on purpose. Set by the generated registry; the ephemeral blocker report reads it to say when such a
  /// read model has no durable input left and can drop the attribute. It changes nothing at runtime.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#read-models-opted-into-mixing</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRegistryMixedOptInTests.cs:Registry_MarksAPerspectiveThatAllowsMixing_AndOnlyThatOneAsync</tests>
  public bool AllowsMixedEphemeralAndSourced { get; init; }

  /// <summary>
  /// The perspective's <c>[DangerouslyAllowMixedEphemeralAndSourcedEvents(Streams = ...)]</c>: whether it lets the
  /// pairs in <see cref="MixedStreamPairs"/> share a stream. <see cref="Attributes.MixedStreams.Refuse"/> without the
  /// attribute or the property (#2255).
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#allowing-mixed-streams</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MixedStreamAllowanceGeneratorTests.cs:Registry_AnAllowingReadModel_CarriesItsPairs_AndTheDefaultCarriesNoneAsync</tests>
  public Attributes.MixedStreams MixedStreams { get; init; }

  /// <summary>
  /// Every (ephemeral type, Sourced type) pair the perspective applies, computed by the generator from its applied
  /// events; empty unless it applies both kinds. A perspective without <see cref="Attributes.MixedStreams.Allow"/> keeps
  /// its pairs refused for every read model (<see cref="MixedStreamAllowance"/>), so it carries them too (#2255).
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#allowing-mixed-streams</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MixedStreamAllowanceGeneratorTests.cs:Registry_AReadModelWithoutTheOptIn_CarriesItsPairs_SoTheyStayRefusedAsync</tests>
  public IReadOnlyList<MixedStreamPair> MixedStreamPairs { get; init; } = [];

  /// <summary>
  /// The event types (runtime form, as the event store names them) whose Apply on this perspective can only purge the
  /// row, computed by the generator from the Apply bodies, as the runner's terminal-purge rule reads them (#1151). Empty
  /// when no Apply can only purge. The purge-marker backfill marks a row it finds missing only when its cursor's last
  /// event is one of these, because only then is the missing row known to be a purge (#2314).
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRegistryUnconditionalPurgeTests.cs</tests>
  public IReadOnlyList<string> UnconditionalPurgeEventTypes { get; init; } = [];

  /// <summary>
  /// The declaring assembly/service name recorded for this perspective's <c>wh_message_associations</c> entries,
  /// computed by the source generator (#3021). Empty when registered manually without an explicit service name.
  /// </summary>
  /// <docs>fundamentals/perspectives/registry</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerRegistryTurnkeyTests.cs:Generator_EmitsServiceNameAndKeepsNoRewindFloor_OnRegistrationInfoAsync</tests>
  public string ServiceName { get; init; } = "";

  /// <summary>
  /// True when the perspective applies only <see cref="EphemeralAttribute"/> events and is not marked
  /// <see cref="Attributes.KeepEphemeralRewindFloorAttribute"/>, so the schema initializer registers a
  /// <see cref="EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE"/> marker alongside its event associations (#2295, #3021).
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#snapshots-follow-what-a-read-model-consumes</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerRegistryTurnkeyTests.cs:Generator_EmitsServiceNameAndKeepsNoRewindFloor_OnRegistrationInfoAsync</tests>
  public bool KeepsNoRewindFloor { get; init; }
}
