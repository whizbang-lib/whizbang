// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.ComponentModel;

namespace Whizbang.Core.Archival;

/// <summary>
/// The stream types whose streams are runs (#2765): a stream that stays open until the framework that owns it takes a
/// retained closed claim (<see cref="RunStreamDeclaration.ClosedClaimKeyPrefix"/> followed by the stream id), such as a
/// saga run's stream. Registered when the assembly that declares the run loads (the saga generator emits the call for every
/// <c>[Saga]</c>), so no host configures them.
/// </summary>
/// <remarks>
/// A run's own events must always land, so <see cref="StreamLifecycleOptions"/> gives each run stream type
/// <see cref="AppendToArchivedPolicy.AutoRestore"/> before configuration binds (an explicit
/// <c>Whizbang:StreamLifecycle:Types:&lt;StreamType&gt;:AppendToArchived</c> still wins), and the end-of-life policy never
/// picks an open run for a trigger that ends the whole stream: an open run that has gone quiet is the stall its own
/// watchdog and deadline resolve, not the end of its life.
/// </remarks>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs</tests>
public static class RunStreamDeclarations {
  private static readonly ConcurrentDictionary<RunStreamDeclaration, byte> _declarations = new();
  private static readonly ConcurrentDictionary<RunEndingEvent, byte> _endings = new();
  private static readonly ConcurrentDictionary<RunStreamEvent, byte> _events = new();

  /// <summary>
  /// Registers a run stream type with one run's closed claim prefix. Called by the saga generator's code and by a hand-written
  /// saga's registration. Several runs can share a stream type (sagas sharing one initiated event, #2772): each distinct
  /// prefix is kept, and a run of the type is closed once any of them exists for it. Registering the same pair again does
  /// nothing.
  /// </summary>
  /// <param name="declaration">The declaration.</param>
  /// <exception cref="ArgumentNullException"><paramref name="declaration"/> is null.</exception>
  /// <exception cref="ArgumentException">The stream type or the closed claim prefix is blank.</exception>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register(RunStreamDeclaration declaration) {
    ArgumentNullException.ThrowIfNull(declaration);
    if (string.IsNullOrWhiteSpace(declaration.StreamType) || string.IsNullOrWhiteSpace(declaration.ClosedClaimKeyPrefix)) {
      throw new ArgumentException(
        $"A run stream declaration needs a stream type and a closed claim prefix; got '{declaration.StreamType}' and '{declaration.ClosedClaimKeyPrefix}'.",
        nameof(declaration));
    }
    _declarations.TryAdd(declaration, 0);
  }

  /// <summary>Every registered run stream type and closed claim prefix, ordered by stream type, then by prefix.</summary>
  /// <returns>The declarations: one per distinct pair, so a stream type shared by several runs appears once per prefix.</returns>
  public static IReadOnlyList<RunStreamDeclaration> All() =>
    [.. _declarations.Keys.OrderBy(d => d.StreamType, StringComparer.Ordinal).ThenBy(d => d.ClosedClaimKeyPrefix, StringComparer.Ordinal)];

  /// <summary>
  /// Registers an event that ends a run of a run stream type, or that opens one again (#3355), so a run that ended before
  /// closed claims were taken can be told from one that never ended. Called with <see cref="Register(RunStreamDeclaration)"/>.
  /// Registering the same event again does nothing.
  /// </summary>
  /// <param name="ending">The event.</param>
  /// <exception cref="ArgumentNullException"><paramref name="ending"/> is null.</exception>
  /// <exception cref="ArgumentException">The stream type or the event type is blank.</exception>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:RegisterEnding_KeepsEachEventOnce_Ordered_AndRefusesNullOrBlankAsync</tests>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void RegisterEnding(RunEndingEvent ending) {
    ArgumentNullException.ThrowIfNull(ending);
    if (string.IsNullOrWhiteSpace(ending.StreamType) || string.IsNullOrWhiteSpace(ending.EventType)) {
      throw new ArgumentException(
        $"A run ending needs a stream type and an event type; got '{ending.StreamType}' and '{ending.EventType}'.", nameof(ending));
    }
    _endings.TryAdd(ending, 0);
  }

  /// <summary>Every registered run ending, ordered by stream type, then by event type.</summary>
  /// <returns>One entry per stream type and event.</returns>
  /// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:RegisterEnding_KeepsEachEventOnce_Ordered_AndRefusesNullOrBlankAsync</tests>
  public static IReadOnlyList<RunEndingEvent> Endings() =>
    [.. _endings.Keys.OrderBy(e => e.StreamType, StringComparer.Ordinal).ThenBy(e => e.EventType, StringComparer.Ordinal).ThenBy(e => e.Reopens)];

  /// <summary>
  /// Registers event types that are stored only on a run's stream (#3359): a stream that holds one is a run, whatever event
  /// was stored on it first. Called by the generated message catalog of every assembly that declares a saga's events, so a
  /// service that only receives another service's runs knows them from the contracts it references; and by the saga
  /// generator's code and a hand-written saga's registration, which also say which run each event belongs to. Registering
  /// the same event again does nothing.
  /// </summary>
  /// <remarks>
  /// It changes no setting of a stream type and asks for no closed claim: only <see cref="Register"/>, called where the saga
  /// runs, does.
  /// An application that removed a saga from its code can keep that saga's stored runs recognized by registering the run
  /// stream type (<see cref="Register"/>) and its events by name.
  /// </remarks>
  /// <param name="events">The events. Never one an item's own stream can hold.</param>
  /// <exception cref="ArgumentNullException"><paramref name="events"/> or one of them is null.</exception>
  /// <exception cref="ArgumentException">An event type is blank.</exception>
  /// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:RegisterEvents_KeepsEachEventOnce_InADeterministicOrder_AndRefusesNullOrBlankAsync</tests>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void RegisterEvents(params IReadOnlyList<RunStreamEvent> events) {
    ArgumentNullException.ThrowIfNull(events);
    foreach (var runEvent in events) {
      ArgumentNullException.ThrowIfNull(runEvent);
      // A blank ending would make every stream a run.
      ArgumentException.ThrowIfNullOrWhiteSpace(runEvent.EventType);
    }
    foreach (var runEvent in events) {
      _events.TryAdd(runEvent, 0);
    }
  }

  /// <summary>Every registered event of a run (#3359), ordered by stream type, then by event type.</summary>
  /// <returns>The events, those a catalog knows to open a run included (their stream type is their own name).</returns>
  /// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:RegisterEvents_KeepsEachEventOnce_InADeterministicOrder_AndRefusesNullOrBlankAsync</tests>
  public static IReadOnlyList<RunStreamEvent> Events() =>
    [.. _events.Keys.OrderBy(e => e.StreamType, StringComparer.Ordinal).ThenBy(e => e.EventType, StringComparer.Ordinal).ThenBy(e => e.IsSuffix)];
}

/// <summary>
/// An event that decides whether a run has ended (#3355): the newest such event on the run's stream says so. An ending ends
/// it; one that reopens it (the run opened again, an item put back) means it has not ended since.
/// </summary>
/// <param name="StreamType">The run stream type, as in <see cref="RunStreamDeclaration.StreamType"/>.</param>
/// <param name="EventType">The event's type as the event store records it: its name and its assembly.</param>
/// <param name="Reopens">Whether the event opens the run again rather than ending it.</param>
/// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
public sealed record RunEndingEvent(string StreamType, string EventType, bool Reopens = false);

/// <summary>One run of a run stream type (#2765), as the framework that owns the run registers it: a stream type shared by
/// several runs (#2772) has one declaration per run.</summary>
/// <param name="StreamType">The stream type as the lifecycle ledger records it: the CLR name, without its assembly, of the
/// event that opens a run.</param>
/// <param name="ClosedClaimKeyPrefix">The key of a run's retained closed claim, up to the stream id: a run whose stream id
/// is <c>s</c> is closed once the claim <c>ClosedClaimKeyPrefix + s</c> exists.</param>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
public sealed record RunStreamDeclaration(string StreamType, string ClosedClaimKeyPrefix);

/// <summary>An event type stored only on the stream of a run (#3359), so a stream that holds one is a run.</summary>
/// <param name="StreamType">The run stream type it belongs to (<see cref="RunStreamDeclaration.StreamType"/>), its own name when it opens the run, or null when runs
/// of any type store it: a stream known to be a run only by such an event is kept, because no policy can be chosen for it.</param>
/// <param name="EventType">The event's CLR name without its assembly, as the event store records it, or the ending of one.</param>
/// <param name="IsSuffix">Whether <paramref name="EventType"/> is the ending of a type name, so that events of a type no longer in
/// the application's code are recognized too.</param>
/// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/RunStreamDeclarationsTests.cs:RegisterEvents_KeepsEachEventOnce_InADeterministicOrder_AndRefusesNullOrBlankAsync</tests>
public sealed record RunStreamEvent(string? StreamType, string EventType, bool IsSuffix = false);
