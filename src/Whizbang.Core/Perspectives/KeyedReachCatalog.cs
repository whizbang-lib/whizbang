// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Perspectives;

/// <summary>How far a keyed perspective's route of one event type reaches.</summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#reach-catalog</docs>
public enum KeyedReach {
  /// <summary>One row, picked by the event's <c>RowKey</c> (<see cref="IRouteOne{TModel, TEvent}"/>).</summary>
  OneRow = 0,

  /// <summary>Every row of the stream the change's predicate matches (<see cref="IRouteMany{TModel, TEvent}"/>): the whole stream's rows are touched.</summary>
  StreamWide = 1,
}

/// <summary>One route of the reach catalog: a keyed perspective, an event type it routes, and how far the route reaches.</summary>
/// <param name="PerspectiveName">The perspective, as cursors are keyed by.</param>
/// <param name="EventType">The routed event type.</param>
/// <param name="Reach">One row or stream-wide.</param>
/// <param name="ReapingAllowed">
/// Whether the perspective is marked <c>[DangerouslyAllowManyRowRoutesOfReapedEvents]</c>, so maintenance may reap a
/// superseding or ephemeral event it routes stream-wide.
/// </param>
/// <docs>fundamentals/perspectives/keyed-perspectives#reach-catalog</docs>
public sealed record KeyedRoutedEvent(string PerspectiveName, Type EventType, KeyedReach Reach, bool ReapingAllowed);

/// <summary>
/// The reach catalog of a service (#3013): for each keyed perspective and each event type it routes, whether the route
/// reaches one row or the whole stream's rows. Every generated keyed runner registers its routes when its assembly
/// loads, so events declare nothing.
/// </summary>
/// <remarks>
/// <para>
/// Maintenance reads it: an event type some keyed perspective routes stream-wide is kept whole, whatever its declaration,
/// unless that perspective is marked <c>[DangerouslyAllowManyRowRoutesOfReapedEvents]</c>. Such an event is stored without
/// the superseding and ephemeral flags, so neither reaper ever deletes it, and the superseding history walk leaves the
/// type alone. A many-row change is not the whole state of anything, and a replay without an older one derives other rows.
/// </para>
/// <para>
/// The build refuses such a route already (WHIZ203); the catalog is the run-time half, which holds for a type whose
/// declaration changes after the perspective was built.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/keyed-perspectives#reach-catalog</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedReachCatalogTests.cs</tests>
public static class KeyedReachCatalog {
  private static readonly ConcurrentDictionary<(string Perspective, Type EventType), KeyedRoutedEvent> _routes = new();
  private static readonly ConcurrentDictionary<Type, bool> _kept = new();
  private static readonly ConcurrentDictionary<string, bool> _keptNames = new(StringComparer.Ordinal);

  /// <summary>Registers one route. A generated keyed runner calls it for each event it routes.</summary>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="eventType">The routed event type.</param>
  /// <param name="reach">One row or stream-wide.</param>
  /// <param name="reapingAllowed">Whether the perspective accepts that maintenance reaps a stream-wide event.</param>
  public static void Register(string perspectiveName, Type eventType, KeyedReach reach, bool reapingAllowed = false) {
    ArgumentException.ThrowIfNullOrWhiteSpace(perspectiveName);
    ArgumentNullException.ThrowIfNull(eventType);
    _routes[(perspectiveName, eventType)] = new KeyedRoutedEvent(perspectiveName, eventType, reach, reapingAllowed);
    if (reach == KeyedReach.StreamWide && !reapingAllowed) {
      _kept[eventType] = true;
      _keptNames[TypeNameFormatter.FormatClrTypeName(eventType)] = true;
    }
  }

  /// <summary>How far <paramref name="perspectiveName"/>'s route of <paramref name="eventType"/> reaches, or null when it does not route it.</summary>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="eventType">The event type.</param>
  /// <returns>The reach, or null.</returns>
  public static KeyedReach? ReachOf(string perspectiveName, Type eventType) =>
    _routes.TryGetValue((perspectiveName, eventType), out var route) ? route.Reach : null;

  /// <summary>
  /// Whether maintenance keeps every event of <paramref name="eventType"/>: some keyed perspective routes it stream-wide
  /// without accepting that it is reaped.
  /// </summary>
  /// <param name="eventType">The event type.</param>
  /// <returns>True when no reaper may delete an event of the type.</returns>
  public static bool KeepsEveryEvent(Type eventType) {
    ArgumentNullException.ThrowIfNull(eventType);
    return _kept.ContainsKey(eventType);
  }

  /// <summary>
  /// <see cref="KeepsEveryEvent(Type)"/> by the catalog's CLR type name (<c>Ns.Outer+Nested</c>), for a payload known only
  /// by its wire type name, as on the transport receive path.
  /// </summary>
  /// <param name="clrTypeName">The event type's CLR name, without an assembly.</param>
  /// <returns>True when no reaper may delete an event of the type.</returns>
  public static bool KeepsEveryEventNamed(string clrTypeName) {
    ArgumentNullException.ThrowIfNull(clrTypeName);
    return _keptNames.ContainsKey(clrTypeName);
  }

  /// <summary>Every registered route, in perspective then event type order.</summary>
  /// <returns>The routes.</returns>
  public static IReadOnlyList<KeyedRoutedEvent> Routes() =>
    [.. _routes.Values
      .OrderBy(static r => r.PerspectiveName, StringComparer.Ordinal)
      .ThenBy(static r => TypeNameFormatter.ForLog(r.EventType), StringComparer.Ordinal)];
}
