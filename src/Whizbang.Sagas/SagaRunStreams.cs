// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Whizbang.Core;
using Whizbang.Core.Archival;

namespace Whizbang.Sagas;

/// <summary>
/// Registers a saga's run stream as a run stream (<see cref="RunStreamDeclarations"/>, #2765): the stream its initiated
/// event opens, closed once the run's retained closed claim (<see cref="Helpers.SagaClosedGuard"/>) exists. Called by the
/// module initializer the saga generator emits for every <c>[Saga]</c>, and by <c>AddSagaService</c> for a hand-written saga
/// (through <see cref="Services.ISagaRunStreamOwner"/>, #2772), so no host configures it.
/// </summary>
/// <remarks>
/// A run's own lifecycle events (its completion, its closing, the abandonment) must land whenever they come. Registered as
/// a run stream, an archived run stream restores itself for them (<see cref="AppendToArchivedPolicy.AutoRestore"/>, unless
/// configuration names another policy for the type), and an open run is never archived by the end-of-life policy for being
/// quiet: a quiet open run is a stall the watchdog and the abandon deadline resolve.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaRunStreamGeneratorTests.cs</tests>
public static class SagaRunStreams {
  /// <summary>Registers the run stream of the saga named <paramref name="sagaName"/>, opened by <typeparamref name="TInitiated"/>.</summary>
  /// <typeparam name="TInitiated">The saga's initiated event: the first event of every run's stream.</typeparam>
  /// <param name="sagaName">The saga's name, as passed to its <c>[Saga("Name")]</c> or to <c>AddSagaService</c>.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <remarks>
  /// The framework's own endings are registered with it. A saga registered this way does not say which event completes it, so
  /// a completed run with no closed claim is not found (#3355); use
  /// <see cref="Register{TInitiated, TCompleted, TReset}"/>.
  /// </remarks>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register<TInitiated>(string sagaName) where TInitiated : ISagaInitiatedEvent {
    RunStreamDeclarations.Register(new RunStreamDeclaration(_streamType<TInitiated>(), Helpers.SagaClosedGuard.ClaimKeyPrefix(sagaName)));
    _ending<TInitiated, TInitiated>(reopens: true);
    _ending<TInitiated, SagaCanceledEvent>();
    _ending<TInitiated, SagaAbandonedEvent>();
    _ending<TInitiated, SagaClosedEvent>();
  }

  /// <summary>
  /// <see cref="Register{TInitiated}"/>, with the events that complete a run and put an item of it back (#3355): a run that
  /// finished before the framework took closed claims is known to have ended by its newest such event. A stall and an outcome
  /// signal are not endings: a run they were published for could still be driven on.
  /// </summary>
  /// <typeparam name="TInitiated">The saga's initiated event: the first event of every run's stream.</typeparam>
  /// <typeparam name="TCompleted">The saga's completed event.</typeparam>
  /// <typeparam name="TReset">The saga's reset event, which opens a run again.</typeparam>
  /// <param name="sagaName">The saga's name.</param>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#runs-that-ended-before-closed-claims</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaRunStreamGeneratorTests.cs:GeneratedSagas_RegisterTheEventsThatEndARun_AndThoseThatOpenItAgainAsync</tests>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register<TInitiated, TCompleted, TReset>(string sagaName)
      where TInitiated : ISagaInitiatedEvent
      where TCompleted : ISagaCompletedEvent
      where TReset : ISagaResetEvent {
    Register<TInitiated>(sagaName);
    _ending<TInitiated, TCompleted>();
    _ending<TInitiated, TReset>(reopens: true);
  }

  private static void _ending<TInitiated, TEvent>(bool reopens = false) =>
    RunStreamDeclarations.RegisterEnding(new RunEndingEvent(_streamType<TInitiated>(), TypeNameFormatter.Format(typeof(TEvent)), reopens));

  private static string _streamType<TInitiated>() => TypeNameFormatter.FormatClrTypeName(typeof(TInitiated));

  /// <summary>
  /// Registers the other events a run opened by <typeparamref name="TInitiated"/> stores on its own stream (#3359), so the
  /// stream is a run whichever of them was stored first. An event an item's own stream can hold is never one of them.
  /// </summary>
  /// <typeparam name="TInitiated">The saga's initiated event.</typeparam>
  /// <param name="runEvents">The event types.</param>
  /// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaRunStreamGeneratorTests.cs:GeneratedSagas_RegisterEveryEventOfTheRun_AndNoItemEventAsync</tests>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void RegisterEvents<TInitiated>(params IReadOnlyList<Type> runEvents) where TInitiated : ISagaInitiatedEvent {
    ArgumentNullException.ThrowIfNull(runEvents);
    RunStreamDeclarations.RegisterEvents([.. runEvents.Select(e => new RunStreamEvent(_streamType<TInitiated>(), TypeNameFormatter.FormatClrTypeName(e)))]);
  }

  // How the names of initiated events end, a [Saga]'s and, by convention, a hand-written one's: a run of a saga since
  // removed from the code still holds one.
  private static readonly string[] _initiatedEventEndings = ["+InitiatedEvent", "SagaInitiatedEvent"];

  /// <summary>
  /// Registers what marks a stream as a run of some saga without saying which (#3359): the framework's own saga events,
  /// each stored on the stream of the run it belongs to, and any event named as an initiated event is, one no longer in
  /// the application's code included.
  /// </summary>
#pragma warning disable CA2255 // a library module initializer, as SagaFrameworkEventStreamIds registers itself
  [ModuleInitializer]
#pragma warning restore CA2255
  internal static void RegisterFrameworkEvents() =>
    RunStreamDeclarations.RegisterEvents([
      .. FrameworkEvents.Select(e => new RunStreamEvent(null, TypeNameFormatter.FormatClrTypeName(e))),
      .. _initiatedEventEndings.Select(ending => new RunStreamEvent(null, ending, IsSuffix: true)),
    ]);

  /// <summary>The framework's own events of a run: each one <see cref="SagaFrameworkEventStreamIds"/> stores on the saga's stream.</summary>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaRunStreamGeneratorTests.cs:TheFrameworksOwnSagaEvents_AreRegisteredAsARunsEvents_OfNoOneTypeAsync</tests>
  internal static IReadOnlyList<Type> FrameworkEvents { get; } = [
    typeof(SagaCompletionWatchdogTickEvent), typeof(SagaCompletionStalledEvent), typeof(SagaContinuationRequestedEvent),
    typeof(SagaCommittedEvent), typeof(SagaRolledBackEvent), typeof(SagaClosedEvent), typeof(SagaCanceledEvent),
    typeof(SagaAbandonedEvent), typeof(SagaAbandonDeadlineEvent), typeof(SagaReclaimDueEvent),
  ];
}
