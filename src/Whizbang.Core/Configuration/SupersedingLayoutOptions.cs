// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lifecycle;

namespace Whizbang.Core.Configuration;

/// <summary>
/// The storage layout of superseding (latest-wins) event types, bound from <c>Whizbang:EventStore:Superseding</c>
/// (#2435). A type's entry overrides what its <see cref="Attributes.SupersedingAttribute"/> declares, so an operator can
/// change a layout without a build.
/// </summary>
/// <example>
/// <code>
/// {
///   "Whizbang": { "EventStore": { "Superseding": { "Types": {
///     "MyApp.Documents.DocumentEmbeddingUpdated": { "Layout": "EnvelopeOnly", "MarkerReplay": "Deliver" }
///   } } } }
/// }
/// </code>
/// </example>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:SupersedingLayouts_BindPerType_AndALayoutThatIsNotBuiltStopsTheHostNamingTheSettingAsync</tests>
public sealed class SupersedingLayoutOptions {
  /// <summary>The configuration section: <c>Whizbang:EventStore:Superseding</c>.</summary>
  public const string SECTION = "Whizbang:EventStore:Superseding";

  /// <summary>
  /// Per superseding event type, by its name with or without the assembly (<c>MyApp.Documents.DocumentEmbeddingUpdated</c>;
  /// a nested type as <c>MyApp.Outer+Nested</c>). Empty by default: every type uses what its attribute declares.
  /// </summary>
  public Dictionary<string, SupersedingTypeOptions> Types { get; } = new(StringComparer.Ordinal);
}

/// <summary>One superseding event type's settings under <c>Whizbang:EventStore:Superseding:Types:&lt;Type&gt;</c> (#2435).</summary>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/SupersedeLayoutsTests.cs</tests>
public sealed class SupersedingTypeOptions {
  /// <summary>
  /// The type's layout, or <see langword="null"/> (the default) to use what its attribute declares. Setting it to
  /// <see cref="SupersedeLayout.Default"/> explicitly returns the type to the framework's choice, whatever its attribute says.
  /// </summary>
  public SupersedeLayout? Layout { get; set; }

  /// <summary>
  /// What a read does with a marker of this type, or <see langword="null"/> (the default) for
  /// <see cref="Lifecycle.MarkerReplay.Deliver"/>.
  /// </summary>
  public MarkerReplay? MarkerReplay { get; set; }
}
