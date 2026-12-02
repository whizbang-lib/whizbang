// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas;
using Whizbang.Sagas.Helpers;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>
/// The initiation event a <c>[Saga]</c> declaration generates carries the run it starts over, and the generated service
/// sets it (#2691).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaStartOverGeneratorTests {

  /// <summary>
  /// The generated service starts a closed run over with an initiation event naming the closed run, and a fresh run's
  /// event names none.
  /// </summary>
  [Test]
  public async Task Generator_InitiatedEvent_CarriesPredecessorSagaIdAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))));
    var svc = new GeneratorTestDefaultSaga.Service(emitter, new SagaOptions(), NullLogger<GeneratorTestDefaultSaga.Service>.Instance);
    var closedRun = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(closedRun, ["a"], null, CancellationToken.None);
    await emitter.Claims.TryClaimAsync(
      SagaClosedGuard.ClaimKey(GeneratorTestDefaultSaga.SagaName, closedRun.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var next = await svc.StartOverAsync(closedRun, ["a"], null, "again", CancellationToken.None);

    var initiated = emitter.Published.OfType<GeneratorTestDefaultSaga.InitiatedEvent>().ToList();
    await Assert.That(initiated.Count).IsEqualTo(2);
    await Assert.That(initiated[0].PredecessorSagaId).IsNull().Because("a fresh run starts over nothing");
    await Assert.That(initiated[1].SagaId).IsEqualTo(next.SagaId);
    ISagaInitiatedEvent asContract = initiated[1];
    await Assert.That(asContract.PredecessorSagaId).IsEqualTo((Guid?)closedRun.SagaId)
      .Because("the generated property implements the contract's, rather than leaving its default");
  }
}
