// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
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
}
