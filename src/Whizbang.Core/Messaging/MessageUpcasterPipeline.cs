// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Whizbang.Core;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Applies the registered <see cref="IEventUpcaster"/>s to an event, and <see cref="ICommandUpcaster"/>s to a command, in a single
/// forward pass, in registration order. The output of each matching upcaster feeds the next
/// upcaster's <see cref="IEventUpcaster.CanUpcast"/>, so chained version bumps (V1→V2→V3)
/// compose when registered oldest-shape-first.
/// </summary>
/// <remarks>
/// <para>
/// A single forward pass is intentional: it is bounded (at most one visit per registered
/// upcaster) and cannot loop, even if an upcaster's output would re-match an earlier upcaster.
/// Register upcasters oldest-shape → newest-shape so a stale event walks the whole chain.
/// </para>
/// <para>
/// AOT-safe: the pipeline only invokes the upcasters' own type checks and constructors — no
/// reflection, no dynamic dispatch beyond the interface call. The no-upcaster case
/// (<see cref="HasAny"/> is <c>false</c>) is a near-free passthrough.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageUpcasterPipelineTests.cs</tests>
public sealed class MessageUpcasterPipeline {
  private readonly Step<IEvent>[] _events;
  private readonly Step<ICommand>[] _commands;

  // One entry per upcaster that declares a type-change (non-empty SourceTypes + TargetTypes). Holds
  // the source/target types in both Type and TypeNameFormatter.Format() string form so the read seam
  // (Type-based) and the rebuild stream-enumeration (EventType-column-name-based) can both scope.
  private readonly TypeChangeContribution[] _typeChanges;

  private sealed record TypeChangeContribution(
      Type[] SourceTypes, string[] SourceTypeNames, Type[] TargetTypes, HashSet<string> TargetTypeNames);

  /// <summary>
  /// Creates a pipeline from the registered upcasters, preserving their order.
  /// </summary>
  /// <param name="upcasters">The upcasters in registration order (oldest-shape first).</param>
  public MessageUpcasterPipeline(IEnumerable<IEventUpcaster> upcasters) : this(upcasters, []) {
  }

  /// <summary>Builds the pipeline of events and of commands, each in registration order.</summary>
  /// <param name="upcasters">The event upcasters.</param>
  /// <param name="commandUpcasters">The command upcasters.</param>
  public MessageUpcasterPipeline(IEnumerable<IEventUpcaster> upcasters, IEnumerable<ICommandUpcaster> commandUpcasters) {
    ArgumentNullException.ThrowIfNull(commandUpcasters);
    ArgumentNullException.ThrowIfNull(upcasters);
    _events = [.. upcasters.Select(static u => new Step<IEvent>(u.CanUpcast, u.Upcast, u.AlsoDeliverOriginalTo, u.SourceTypes, u.TargetTypes))];
    _commands = [.. commandUpcasters.Select(static u => new Step<ICommand>(u.CanUpcast, u.Upcast, u.AlsoDeliverOriginalTo, u.SourceTypes, u.TargetTypes))];
    _typeChanges = [.. _events.Select(static s => (s.SourceTypes, s.TargetTypes)).Concat(_commands.Select(static s => (s.SourceTypes, s.TargetTypes)))
      .Where(u => u.SourceTypes.Count > 0 && u.TargetTypes.Count > 0)
      .Select(u => new TypeChangeContribution(
        SourceTypes: [.. u.SourceTypes],
        SourceTypeNames: [.. u.SourceTypes.Select(TypeNameFormatter.Format)],
        TargetTypes: [.. u.TargetTypes],
        TargetTypeNames: new HashSet<string>(u.TargetTypes.Select(TypeNameFormatter.Format), StringComparer.Ordinal)))];
    ChangedTypes = [.. _typeChanges.SelectMany(static c => c.TargetTypes).Distinct()];
  }

  /// <summary>
  /// <c>true</c> when at least one upcaster is registered. Callers can short-circuit the read
  /// path entirely when this is <c>false</c>.
  /// </summary>
  public bool HasAny => _events.Length + _commands.Length > 0;

  /// <summary>
  /// <c>true</c> when at least one registered upcaster declares a type-change
  /// (<see cref="IEventUpcaster.SourceTypes"/> + <see cref="IEventUpcaster.TargetTypes"/>). Callers
  /// that scope reads by event type can skip the augmentation work entirely when this is <c>false</c>.
  /// </summary>
  public bool HasTypeChanges => _typeChanges.Length > 0;

  /// <summary>
  /// The extra stored input <see cref="Type"/>s to include when reading for a perspective that
  /// subscribes to <paramref name="requestedTypes"/>: the <see cref="IEventUpcaster.SourceTypes"/>
  /// of any type-change upcaster whose <see cref="IEventUpcaster.TargetTypes"/> intersect the request
  /// (and that aren't already requested). Empty when nothing applies — the common case.
  /// </summary>
  public IReadOnlyList<Type> ExtraInputTypesFor(IReadOnlyList<Type> requestedTypes) =>
    _reach(requestedTypes, static c => c.TargetTypes, static c => c.SourceTypes);

  /// <summary>
  /// The <see cref="TypeNameFormatter.Format"/> names of the extra stored input types to include
  /// when scoping a rebuild's stream enumeration to a perspective subscribing to
  /// <paramref name="requestedTypeNames"/>. The name-based twin of <see cref="ExtraInputTypesFor"/>,
  /// for callers that match against the event store's <c>EventType</c> string column.
  /// </summary>
  public IReadOnlyList<string> ExtraInputTypeNamesFor(IReadOnlyList<string> requestedTypeNames) =>
    _reach(requestedTypeNames, static c => c.TargetTypeNames, static c => c.SourceTypeNames);

  /// <summary>Every type a declared type change makes, in no particular order.</summary>
  internal IReadOnlyList<Type> ChangedTypes { get; }

  /// <summary>
  /// The stored names of the types the event <paramref name="storedTypeName"/> names can become, through as many upcasters as
  /// it takes; empty when none reads it. The receive gate keeps an event when something here consumes one of them (#2837).
  /// </summary>
  /// <param name="storedTypeName">The event's type name, as <see cref="TypeNameFormatter.Format(Type)"/> writes it.</param>
  internal IReadOnlyList<string> TypeNamesMadeFrom(string storedTypeName) =>
    _typeChanges.Length == 0 ? [] : _reach([storedTypeName], static c => c.SourceTypeNames, static c => c.TargetTypeNames);

  /// <summary>
  /// What upcasters read to make one of <paramref name="handled"/>, each as handled in its own namespace: a command is sent to
  /// the inbox of the namespace its type is in, and subscriptions are made from this list.
  /// </summary>
  /// <param name="handled">What the service handles, by its own types.</param>
  internal IEnumerable<HandledMessageInfo> SourcesOfHandled(IReadOnlyList<HandledMessageInfo> handled) {
    var byName = handled.ToLookup(static h => h.MessageTypeName, StringComparer.Ordinal);
    return _typeChanges.SelectMany(static c => c.SourceTypeNames).Distinct(StringComparer.Ordinal).SelectMany(source => {
      var name = Generated.WhizbangReceptorRegistryQuery.NormalizeTypeName(source);
      return byName.Contains(name)
        ? []
        : TypeNamesMadeFrom(source).SelectMany(made => byName[Generated.WhizbangReceptorRegistryQuery.NormalizeTypeName(made)]).Take(1)
          .Select(made => made with { MessageTypeName = name, ContractNamespace = TypeNameFormatter.GetNamespace(source)?.ToLowerInvariant() ?? string.Empty });
    });
  }

  // What the type changes lead to from a set of types, step by step, without that set. A type is added once, so upcasters
  // that undo each other end.
  private List<T> _reach<T>(
      IReadOnlyList<T> from, Func<TypeChangeContribution, IReadOnlyCollection<T>> entry, Func<TypeChangeContribution, IReadOnlyCollection<T>> exit) {
    var reached = new List<T>();
    if (_typeChanges.Length == 0) {
      return reached;
    }
    var known = new HashSet<T>(from);
    int before;
    do {
      before = known.Count;
      foreach (var change in _typeChanges.Where(c => entry(c).Any(known.Contains))) {
        reached.AddRange(exit(change).Where(known.Add));
      }
    } while (known.Count > before);
    return reached;
  }

  /// <summary>
  /// Runs the event through every registered upcaster once, in order, applying each whose
  /// <see cref="IEventUpcaster.CanUpcast"/> returns <c>true</c> to the current (possibly already
  /// transformed) event. Returns the event unchanged when no upcaster matches.
  /// </summary>
  /// <param name="event">The deserialized event.</param>
  /// <returns>The upcasted event (or the same instance when nothing matched).</returns>
  public IEvent Apply(IEvent @event) => Apply(@event, contract: null);

  /// <summary><see cref="Apply(IEvent)"/> for an event whose stored version may be known (#3372).</summary>
  /// <param name="event">The deserialized event.</param>
  /// <param name="contract">The version it was written as, or null when that isn't known.</param>
  /// <returns>The upcasted event (or the same instance when nothing matched).</returns>
  public IEvent Apply(IEvent @event, Whizbang.Core.Observability.MessageContractStamp? contract) => _apply(@event, contract, _events);

  /// <summary>
  /// A received message as its handlers get it: an event through the event upcasters, a command through the command ones,
  /// anything else as it is.
  /// </summary>
  /// <param name="message">The deserialized message.</param>
  /// <param name="contract">The version it was written as, or null when that isn't known.</param>
  /// <returns>The converted message, or the same instance when nothing matched.</returns>
  internal object ApplyToReceived(object message, Whizbang.Core.Observability.MessageContractStamp? contract) => message switch {
    IEvent @event => _apply(@event, contract, _events),
    ICommand command => _apply(command, contract, _commands),
    _ => message,
  };

  private sealed record Step<T>(
    Func<T, Whizbang.Core.Observability.MessageContractStamp?, bool> Can, Func<T, T> Upcast, Func<Type, bool> AlsoDeliverOriginalTo,
    IReadOnlyList<Type> SourceTypes, IReadOnlyList<Type> TargetTypes);

  private static T _apply<T>(T message, Whizbang.Core.Observability.MessageContractStamp? contract, Step<T>[] steps) where T : class, IMessage {
    ArgumentNullException.ThrowIfNull(message);

    var current = message;
    var version = contract;
    List<ConvertedOriginal>? originals = null;
    // Where is lazy, so each upcaster is asked about the message as it stands after the ones before it.
    foreach (var step in steps.Where(s => s.Can(current, version))) {
      var original = current;
      current = step.Upcast(original);
      ArgumentNullException.ThrowIfNull(current);
      if (current.GetType() != original.GetType()) {
        (originals ??= []).Add(new(original, version, step.AlsoDeliverOriginalTo));
      }
      // What an upcaster makes is what this build's type is, so the next one isn't told of the version it replaced.
      version = MessageContracts.Registered.StampOf(current.GetType());
    }
    if (!ReferenceEquals(current, message)) {
      ConvertedOriginals.Record(current, originals ?? []);
    }
    return current;
  }
}
