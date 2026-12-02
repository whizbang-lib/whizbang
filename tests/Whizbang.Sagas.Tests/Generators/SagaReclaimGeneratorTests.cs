// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Sagas;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>
/// The progress disposition a <c>[Saga]</c> declares reaches the runtime registry, and a closed run's reclaim trigger
/// reaches the generated service (#2695). End-to-end: the declarations in <c>GeneratorTestSagas.cs</c> are compiled by the
/// saga generator in this project and registered by the emitted module initializer at assembly load.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaReclaimGeneratorTests {

  /// <summary>A declared Archive or Keep is registered at load; a saga that declared nothing (Delete) registers nothing.</summary>
  [Test]
  public async Task Generator_ProgressDisposition_IsRegisteredByTheModuleInitializerAsync() {
    await Assert.That(SagaProgressRegistry.For("GeneratorTestArchived")).IsEqualTo((SagaProgressDisposition?)SagaProgressDisposition.Archive);
    await Assert.That(SagaProgressRegistry.For("GeneratorTestKept")).IsEqualTo((SagaProgressDisposition?)SagaProgressDisposition.Keep);
    await Assert.That(SagaProgressRegistry.For("GeneratorTestDefault")).IsNull().Because("the default needs no registration");
  }

  /// <summary>
  /// The generated reclaim receptor hands its own saga's trigger to the generated service, which asks the reclaimer for the
  /// saga stream alone (a generated saga writes its progress there), and leaves another saga's trigger alone.
  /// </summary>
  [Test]
  public async Task GeneratedReclaimHandler_ReclaimsItsOwnSagasRun_AndIgnoresOthersAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(DateTimeOffset.UnixEpoch))) {
      Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.Reclaimed, DateTimeOffset.UnixEpoch, 0, 5),
    };
    var service = new GeneratorTestDefaultSaga.Service(emitter, new SagaOptions(), NullLogger<GeneratorTestDefaultSaga.Service>.Instance);
    var handler = new GeneratorTestDefaultSaga.SagaReclaimDueHandler(service);
    var sagaId = Guid.CreateVersion7();

    await handler.HandleAsync(new SagaReclaimDueEvent { SagaName = "SomeOtherSaga", StreamId = sagaId }, CancellationToken.None);
    await Assert.That(emitter.ReclaimRequests).IsEmpty();

    await handler.HandleAsync(new SagaReclaimDueEvent { SagaName = GeneratorTestDefaultSaga.SagaName, StreamId = sagaId }, CancellationToken.None);
    var request = emitter.ReclaimRequests.Single();
    await Assert.That(request.RunStreamId).IsEqualTo((Guid?)sagaId);
    await Assert.That(request.ItemStreamIds).IsEmpty();
  }
}
