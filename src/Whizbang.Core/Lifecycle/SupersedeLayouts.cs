// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Lifecycle;

/// <summary>Where a superseding type's resolved layout came from (#2435).</summary>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
public enum SupersedeLayoutSource {
  /// <summary>Nothing names a layout for the type.</summary>
  Default,

  /// <summary>The type's <see cref="Attributes.SupersedingAttribute.Layout"/>.</summary>
  Attribute,

  /// <summary><c>Whizbang:EventStore:Superseding:Types:&lt;Type&gt;:Layout</c>, which wins over the attribute.</summary>
  Configuration,
}

/// <summary>One superseding event type's layout as this service resolved it at startup (#2435).</summary>
/// <param name="EventType">The event type.</param>
/// <param name="Layout">The layout the type's older copies are given. <see cref="SupersedeLayout.Default"/> keeps them whole
/// in this release.</param>
/// <param name="Source">Where the layout came from.</param>
/// <param name="MarkerReplay">What a read does with a marker of the type.</param>
/// <param name="Reason">Why, in words, for the startup report.</param>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/SupersedeLayoutsTests.cs</tests>
public sealed record ResolvedSupersedeLayout(
  Type EventType, SupersedeLayout Layout, SupersedeLayoutSource Source, MarkerReplay MarkerReplay, string Reason);

/// <summary>
/// The layout of every superseding event type, resolved once at startup (#2435): configuration
/// (<see cref="SupersedingLayoutOptions"/>) over the type's attribute over <see cref="SupersedeLayout.Default"/>. The
/// database driver writes it where the superseded-event reaper reads it, every read asks it what to do with a marker, and
/// the startup report names each type's layout.
/// </summary>
/// <remarks>
/// A layout this release does not build (<see cref="SupersedeLayout.Archive"/>, <see cref="SupersedeLayout.Layered"/>,
/// <see cref="SupersedeLayout.ReplaceInPlace"/>) stops the host at startup, naming the setting, as every other explicitly
/// configured feature that cannot run does. <see cref="SupersedeLayout.Default"/> never stops it: it keeps every copy
/// whole until the layouts it stands for are built.
/// </remarks>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/SupersedeLayoutsTests.cs</tests>
public sealed class SupersedeLayouts {
  private readonly Dictionary<string, MarkerReplay> _markerReplayByName;

  private SupersedeLayouts(IReadOnlyList<ResolvedSupersedeLayout> types, IReadOnlyList<string> unmatchedKeys) {
    Types = types;
    UnmatchedKeys = unmatchedKeys;
    _markerReplayByName = types.ToDictionary(t => _nameOf(t.EventType), t => t.MarkerReplay, StringComparer.Ordinal);
  }

  /// <summary>Every superseding event type with its resolved layout, in name order.</summary>
  public IReadOnlyList<ResolvedSupersedeLayout> Types { get; }

  /// <summary>
  /// The keys under <c>Whizbang:EventStore:Superseding:Types</c> that name no superseding event type of this service, in
  /// ordinal order. Not a failure (one configuration may serve several services); the startup report warns about each,
  /// since the entry does nothing here.
  /// </summary>
  public IReadOnlyList<string> UnmatchedKeys { get; }

  /// <summary>Whether this release builds <paramref name="layout"/>.</summary>
  /// <param name="layout">The layout.</param>
  /// <returns>True for <see cref="SupersedeLayout.Default"/>, <see cref="SupersedeLayout.EnvelopeOnly"/> and
  /// <see cref="SupersedeLayout.RemoveOlder"/>.</returns>
  public static bool IsBuilt(SupersedeLayout layout) =>
    layout is SupersedeLayout.Default or SupersedeLayout.EnvelopeOnly or SupersedeLayout.RemoveOlder;

  /// <summary>The configuration key that sets the layout of <paramref name="eventType"/>.</summary>
  /// <param name="eventType">The event type.</param>
  /// <returns><c>Whizbang:EventStore:Superseding:Types:&lt;Type&gt;:Layout</c>.</returns>
  public static string LayoutSetting(Type eventType) {
    ArgumentNullException.ThrowIfNull(eventType);
    return $"{SupersedingLayoutOptions.SECTION}:Types:{_nameOf(eventType)}:Layout";
  }

  /// <summary>The layouts of every registered superseding type under <paramref name="options"/>.</summary>
  /// <param name="options">The configured layouts.</param>
  /// <returns>The resolved layouts.</returns>
  public static SupersedeLayouts Resolve(SupersedingLayoutOptions options) =>
    Resolve(options, SupersedingEvents.Types(), SupersedingEvents.DeclaredLayoutOf);

  /// <summary>The layouts of <paramref name="eventTypes"/> under <paramref name="options"/>.</summary>
  /// <param name="options">The configured layouts.</param>
  /// <param name="eventTypes">The superseding event types.</param>
  /// <param name="declared">The layout each type declares on its attribute.</param>
  /// <returns>The resolved layouts.</returns>
  public static SupersedeLayouts Resolve(
      SupersedingLayoutOptions options, IReadOnlyList<Type> eventTypes, Func<Type, SupersedeLayout> declared) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(eventTypes);
    ArgumentNullException.ThrowIfNull(declared);
    var configured = _byName(options);
    var resolved = new List<ResolvedSupersedeLayout>();
    foreach (var type in eventTypes.OrderBy(_nameOf, StringComparer.Ordinal)) {
      var entry = configured.GetValueOrDefault(_nameOf(type))?.FirstOrDefault();
      var replay = entry?.Value.MarkerReplay ?? MarkerReplay.Deliver;
      var fromAttribute = declared(type);
      if (entry?.Value.Layout is { } fromConfiguration) {
        resolved.Add(new ResolvedSupersedeLayout(type, fromConfiguration, SupersedeLayoutSource.Configuration, replay,
          _reason(fromConfiguration, $"set by {SupersedingLayoutOptions.SECTION}:Types:{entry.Value.Key}:Layout")));
      } else if (fromAttribute != SupersedeLayout.Default) {
        resolved.Add(new ResolvedSupersedeLayout(type, fromAttribute, SupersedeLayoutSource.Attribute, replay,
          _reason(fromAttribute, "declared on the type")));
      } else {
        resolved.Add(new ResolvedSupersedeLayout(type, SupersedeLayout.Default, SupersedeLayoutSource.Default, replay,
          _reason(SupersedeLayout.Default, "no layout is declared or configured")));
      }
    }
    var known = new HashSet<string>(eventTypes.Select(_nameOf), StringComparer.Ordinal);
    return new SupersedeLayouts(resolved,
      [.. options.Types.Keys.Where(k => !known.Contains(RuleTypeName.Of(k))).Order(StringComparer.Ordinal)]);
  }

  /// <summary>
  /// Why the layouts cannot be applied: a layout this release does not build, named by configuration or by an attribute;
  /// a value that is no layout or no marker replay at all; or two configuration entries for one type. Each failure names
  /// the setting that fixes it.
  /// </summary>
  /// <param name="options">The configured layouts.</param>
  /// <param name="eventTypes">The superseding event types.</param>
  /// <param name="declared">The layout each type declares on its attribute.</param>
  /// <returns>The failures; empty when the layouts can be applied.</returns>
  public static IReadOnlyList<string> Validate(
      SupersedingLayoutOptions options, IReadOnlyList<Type> eventTypes, Func<Type, SupersedeLayout> declared) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(eventTypes);
    ArgumentNullException.ThrowIfNull(declared);
    const string CHOICES = "Set it to EnvelopeOnly (keep the envelope, give up the body), RemoveOlder (remove the older copy) "
      + "or Default (keep every copy whole).";
    var failures = new List<string>();
    var configured = _byName(options);
    foreach (var (name, entries) in configured.OrderBy(e => e.Key, StringComparer.Ordinal)) {
      if (entries.Count > 1) {
        failures.Add($"{SupersedingLayoutOptions.SECTION}:Types holds {entries.Count} entries for {name}: "
          + $"{string.Join(", ", entries.Select(e => $"'{e.Key}'"))}. Keep one.");
      }
      foreach (var (key, value) in entries) {
        if (value.Layout is { } layout && !IsBuilt(layout)) {
          failures.Add($"{SupersedingLayoutOptions.SECTION}:Types:{key}:Layout is {layout}, which {_unbuilt(layout)}. {CHOICES}");
        }
        if (value.MarkerReplay is { } replay && !Enum.IsDefined(replay)) {
          failures.Add($"{SupersedingLayoutOptions.SECTION}:Types:{key}:MarkerReplay is {replay}; it is Deliver or Skip.");
        }
      }
    }
    foreach (var type in eventTypes.OrderBy(_nameOf, StringComparer.Ordinal)) {
      var overridden = configured.GetValueOrDefault(_nameOf(type))?.Exists(e => e.Value.Layout is not null) == true;
      var layout = declared(type);
      if (!overridden && !IsBuilt(layout)) {
        failures.Add($"{_nameOf(type)} declares [Superseding(Layout = SupersedeLayout.{layout})], which {_unbuilt(layout)}. "
          + $"Change the attribute, or override it with {LayoutSetting(type)}. {CHOICES}");
      }
    }
    return failures;
  }

  /// <summary>
  /// What a read does with a marker stored under <paramref name="storedEventType"/>; <see cref="MarkerReplay.Deliver"/> for
  /// a type this service does not declare superseding.
  /// </summary>
  /// <param name="storedEventType">The stored, wire or bare type name of the marker.</param>
  /// <returns>The type's marker replay.</returns>
  public MarkerReplay MarkerReplayOf(string storedEventType) {
    ArgumentNullException.ThrowIfNull(storedEventType);
    return _markerReplayByName.GetValueOrDefault(RuleTypeName.Of(storedEventType), MarkerReplay.Deliver);
  }

  // The configured entries by the type name they name, without its assembly; more than one entry under a name is a
  // failure Validate reports, and Resolve reads the first in ordinal key order.
  private static Dictionary<string, List<KeyValuePair<string, SupersedingTypeOptions>>> _byName(SupersedingLayoutOptions options) =>
    options.Types.Where(e => e.Value is not null).OrderBy(e => e.Key, StringComparer.Ordinal)
      .GroupBy(e => RuleTypeName.Of(e.Key), StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

  private static string _nameOf(Type type) => RuleTypeName.Of(TypeNameFormatter.FormatClrTypeName(type));

  private static string _unbuilt(SupersedeLayout layout) => Enum.IsDefined(layout)
    ? "this release of Whizbang does not build yet"
    : "is not a superseding layout";

  private static string _reason(SupersedeLayout layout, string source) => layout switch {
    SupersedeLayout.Default => $"{source}: older copies are kept whole and stay queued, since the default layouts "
      + "(Layered, or Archive with an archive store) are not in this release; choose EnvelopeOnly or RemoveOlder to save space",
    SupersedeLayout.EnvelopeOnly => $"{source}: an older copy keeps its envelope and gives up its body",
    SupersedeLayout.RemoveOlder => $"{source}: an older copy is removed, which leaves a hole in its stream",
    _ => source,
  };
}

/// <summary>
/// Stops the host at startup on superseding layouts that cannot be applied (#2435): a layout this release does not
/// build, a value that is no layout, or two configuration entries for one type. Each failure names the setting.
/// </summary>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:SupersedingLayouts_BindPerType_AndALayoutThatIsNotBuiltStopsTheHostNamingTheSettingAsync</tests>
public sealed class SupersedingLayoutOptionsValidator : IValidateOptions<SupersedingLayoutOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, SupersedingLayoutOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = SupersedeLayouts.Validate(options, SupersedingEvents.Types(), SupersedingEvents.DeclaredLayoutOf);
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
