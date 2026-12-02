// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>
/// The abandon timeframe a <c>[Saga]</c> declares reaches the runtime registry, parsed at build time, and the run's
/// deadline reaches the generated service (#2693). End-to-end: the declarations in <c>GeneratorTestSagas.cs</c> are
/// compiled by the saga generator in this project and registered by the emitted module initializer at assembly load.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaAbandonGeneratorTests {

  /// <summary>Every declared saga is in the registry without anyone calling Register, with or without a generated service.</summary>
  [Test]
  public async Task GeneratedSagas_AbandonAfter_AreRegisteredAtLoadAsync() {
    await Assert.That(SagaAbandonRegistry.For("GeneratorTestDefault")).IsEqualTo((TimeSpan?)TimeSpan.FromDays(1));
    await Assert.That(SagaAbandonRegistry.For("GeneratorTestCustomBase")).IsEqualTo((TimeSpan?)TimeSpan.FromDays(1));
    await Assert.That(SagaAbandonRegistry.For("GeneratorTestSignalsOutcome")).IsEqualTo((TimeSpan?)TimeSpan.FromDays(2))
      .Because("GenerateService = false does not exempt a saga: the attribute still carries it");
    await Assert.That(SagaAbandonRegistry.For("StreamProbe")).IsEqualTo((TimeSpan?)TimeSpan.FromMinutes(30));
  }

  /// <summary>
  /// The generated deadline receptor hands its own saga's deadline to the generated service, which abandons the run,
  /// and leaves another saga's deadline alone.
  /// </summary>
  [Test]
  public async Task GeneratedDeadlineHandler_AbandonsItsOwnSagasRun_AndIgnoresOthersAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(DateTimeOffset.UnixEpoch)));
    var service = new GeneratorTestDefaultSaga.Service(emitter, new SagaOptions(), NullLogger<GeneratorTestDefaultSaga.Service>.Instance);
    var handler = new GeneratorTestDefaultSaga.SagaAbandonDeadlineHandler(service);
    var sagaId = Guid.CreateVersion7();

    await handler.HandleAsync(new SagaAbandonDeadlineEvent { SagaName = "SomeOtherSaga", StreamId = sagaId }, CancellationToken.None);
    await Assert.That(emitter.Published).IsEmpty();

    await handler.HandleAsync(new SagaAbandonDeadlineEvent { SagaName = GeneratorTestDefaultSaga.SagaName, StreamId = sagaId }, CancellationToken.None);
    await Assert.That(emitter.Published.OfType<SagaAbandonedEvent>().Single().StreamId).IsEqualTo(sagaId);
  }
}
