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
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register<TInitiated>(string sagaName) where TInitiated : ISagaInitiatedEvent =>
    RunStreamDeclarations.Register(new RunStreamDeclaration(
      TypeNameFormatter.FormatClrTypeName(typeof(TInitiated)), Helpers.SagaClosedGuard.ClaimKeyPrefix(sagaName)));
}
