// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Sagas;

namespace Whizbang.Sagas.Tests.Generators;

// Shared by the unit and component projects (one source, compiled into both), so the saga generator
// emits these sagas in each test assembly.

// ── Saga declarations the generator will pick up ───────────────────────

[Saga("GeneratorTestDefault", AbandonAfter = "1.00:00:00")]
public partial class GeneratorTestDefaultSaga;

public class FakeProjectEventBase : Whizbang.Core.IEvent {
  /// <summary>A stream id of the base's own, which every emitted saga event replaces: each declares
  /// <c>[StreamId(Override = true)] SagaId</c>, so it is stored on its saga's stream (#2763). The base
  /// carries one so the base type itself satisfies stream-id resolution (WHIZ009).</summary>
  [Whizbang.Core.StreamId] public Guid StreamEntityId { get; set; }
  public Guid MessageId { get; set; } = Guid.NewGuid();
}

[Saga<FakeProjectEventBase>("GeneratorTestCustomBase", AbandonAfter = "1.00:00:00")]
public partial class GeneratorTestCustomBaseSaga;

/// <summary>A saga followed by enrichment over what it wrote, and by cleanup if it was abandoned.</summary>
[Saga("GeneratorTestChained", AbandonAfter = "1.00:00:00")]
[ContinuesWith("GeneratorTestFollowOn")]
[ContinuesWith("GeneratorTestCleanup", SagaContinuationTriggers.Failed)]
public partial class GeneratorTestChainedSaga;

/// <summary>A saga followed by cleanup only when a caller canceled it; no generated service, so no receptor to register.</summary>
[Saga("GeneratorTestCanceledChain", GenerateService = false, AbandonAfter = "2.00:00:00")]
[ContinuesWith("GeneratorTestCanceledCleanup", SagaContinuationTriggers.Canceled)]
public partial class GeneratorTestCanceledChainSaga;

/// <summary>
/// A saga whose steps must not outlive a failed run. No generated service, because a generated one
/// brings a watchdog receptor every test host in this project would then have to register it for.
/// </summary>
[Saga("GeneratorTestSignalsOutcome", GenerateService = false, AbandonAfter = "2.00:00:00")]
[SignalsOutcome]
public partial class GeneratorTestSignalsOutcomeSaga;

/// <summary>A saga that keeps a partly failed run, declared without a generated service.</summary>
[Saga("GeneratorTestTolerantOutcome", GenerateService = false, AbandonAfter = "2.00:00:00")]
[SignalsOutcome(OnCompletedWithFailures = SagaOutcome.Commit)]
public partial class GeneratorTestTolerantOutcomeSaga;

/// <summary>A saga whose closed runs' progress is archived rather than deleted (#2695); no generated service.</summary>
[Saga("GeneratorTestArchived", GenerateService = false, AbandonAfter = "1.00:00:00", Progress = SagaProgressDisposition.Archive)]
public partial class GeneratorTestArchivedSaga;

/// <summary>A saga whose closed runs keep their progress (#2695); no generated service.</summary>
[Saga("GeneratorTestKept", GenerateService = false, AbandonAfter = "1.00:00:00", Progress = SagaProgressDisposition.Keep)]
public partial class GeneratorTestKeptSaga;
