// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Services;

/// <summary>
/// A saga service that knows the stream its runs open, so registering it registers that stream as a run stream (#2772):
/// <see cref="SagaServiceCollectionExtensions.AddSagaService{TService}"/> calls <see cref="RegisterRunStream"/> with the
/// saga's name, and no host configures anything more.
/// </summary>
/// <remarks>
/// <para>
/// <c>BaseSagaService</c> implements it for every hand-written saga service: a run's stream is opened by the service's
/// initiated event (<c>TInit</c>), so it registers <see cref="SagaRunStreams.Register{TInitiated}"/> of <c>TInit</c>. The
/// initiated event comes from the service's own type, so a registration can never name another saga's event.
/// </para>
/// <para>
/// A service that opens its runs with an event of a type derived from its <c>TInit</c> (its <c>BuildInitiatedEvent</c>
/// returns the derived type) re-implements the interface naming that type, since the lifecycle ledger records a stream's
/// type as the type of the event that opened it:
/// <code>
/// public sealed class ImportSagaService : BaseSagaService&lt;SagaInitiatedEvent, ...&gt;, ISagaRunStreamOwner {
///   static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) =&gt; 
///     SagaRunStreams.Register&lt;ImportInitiatedEvent, ImportCompletedEvent, ImportResetEvent&gt;(sagaName);
/// }
/// </code>
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/whizbang-sagas#registering-a-saga</docs>
/// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs</tests>
public interface ISagaRunStreamOwner {
  /// <summary>Registers the run stream of the saga named <paramref name="sagaName"/> (<see cref="SagaRunStreams.Register{TInitiated, TCompleted, TReset}"/>).</summary>
  /// <param name="sagaName">The saga's name: its closed claim is keyed by it.</param>
  /// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs:AddSagaService_RegistersTheRunStreamOfTheServicesInitiatedEvent_WithTheSagasClosedClaimAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs:AServiceThatReimplementsTheRunStreamOwner_RegistersTheTypeItNamesAsync</tests>
  static abstract void RegisterRunStream(string sagaName);
}
