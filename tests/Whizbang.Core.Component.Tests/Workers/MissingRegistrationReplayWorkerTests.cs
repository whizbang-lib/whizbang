// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Component.Tests.Workers;

/// <summary>
/// A dead letter the build had no serializer registration for is held on that build and replayed once by the first start
/// of a later build, with no operator action (#3220). The recovery worker asks the store for the replay at startup, beside
/// the generation replay, and gives a replayed row of an earlier build its one attempt although its reason's rule allows
/// none; a row of this build, or one whose attempt is spent, is held.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
/// <code-under-test>src/Whizbang.Core/Workers/DeadLetterRecoveryWorker.cs</code-under-test>
public class MissingRegistrationReplayWorkerTests {
  private const string CURRENT = "build/2";
  private const string EARLIER = "build/1";

  [Test]
  public async Task AtStartup_TheHeldRowsOfTheMissingRegistrationReason_AreReplayedOntoThisBuildAsync() {
    var fake = new ReplayingFakeStore { ReplayReturn = 2 };

    var worker = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions { GenerationReplayStaggerMinutes = 17 });

    var (generation, reasons, stagger) = fake.ReplayCalls.Single();
    await Assert.That(generation).IsEqualTo(CURRENT);
    await Assert.That(reasons).IsEquivalentTo([MessageFailureReason.SerializerRegistrationMissing])
      .Because("only the build's gap is replayed; a malformed payload (SerializationError) stays held for review");
    await Assert.That(stagger).IsEqualTo(17)
      .Because("the replay is paced like the generation replay it runs beside");
    await Assert.That(worker.TotalGenerationReplays).IsEqualTo(2L)
      .Because("the replayed rows are re-offers of the deploy, so they count toward the sweep (and start its canary)");
  }

  [Test]
  public async Task AReplayedRowOfAnEarlierBuild_IsGivenItsOneAttempt_ThoughItsRuleAllowsNoneAsync() {
    var fake = new FakeStore();
    var entry = _entry(EARLIER, recoveryAttempts: 0);
    fake.Batches.Enqueue([entry]);

    var worker = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(fake.RecoverCalls).IsEquivalentTo([entry.DeadLetterId])
      .Because("a build that registers the type reads the same bytes, so the row it replayed is re-driven");
    await Assert.That(fake.HoldCalls).IsEmpty();
    await Assert.That(worker.TotalRecovered).IsEqualTo(1L);
  }

  [Test]
  public async Task ARowOfThisBuild_IsHeld_NotRetriedAsync() {
    var fake = new FakeStore();
    var entry = _entry(CURRENT, recoveryAttempts: 0);
    fake.Batches.Enqueue([entry]);

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(fake.HoldCalls).IsEquivalentTo([entry.DeadLetterId])
      .Because("the build that dead-lettered it fails it the same way on every retry");
    await Assert.That(fake.RecoverCalls).IsEmpty();
  }

  [Test]
  public async Task AReplayedRowWhoseAttemptIsSpent_IsHeld_NeverLoopedAsync() {
    var fake = new FakeStore();
    var entry = _entry(EARLIER, recoveryAttempts: 1);
    fake.Batches.Enqueue([entry]);

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(fake.HoldCalls).IsEquivalentTo([entry.DeadLetterId])
      .Because("the replay gives one attempt; a row that spent it goes back to held for review");
    await Assert.That(fake.RecoverCalls).IsEmpty();
  }

  [Test]
  public async Task AMalformedPayloadOfAnEarlierBuild_IsHeld_NotGivenAnAttemptAsync() {
    var fake = new FakeStore();
    var entry = _entry(EARLIER, recoveryAttempts: 0) with { FailureReason = MessageFailureReason.SerializationError };
    fake.Batches.Enqueue([entry]);

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(fake.HoldCalls).IsEquivalentTo([entry.DeadLetterId]);
    await Assert.That(fake.RecoverCalls).IsEmpty();
  }

  [Test]
  public async Task WithTheSwitchOff_NothingIsReplayed_AndAnEarlierBuildsRowIsHeldAsync() {
    var fake = new ReplayingFakeStore();
    var entry = _entry(EARLIER, recoveryAttempts: 0);
    fake.Batches.Enqueue([entry]);

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions { ReplayMissingRegistrationsAfterDeploy = false });

    await Assert.That(fake.ReplayCalls).IsEmpty();
    await Assert.That(fake.HoldCalls).IsEquivalentTo([entry.DeadLetterId]);
    await Assert.That(fake.RecoverCalls).IsEmpty();
  }

  [Test]
  public async Task WithTheGenerationReplayOff_NothingIsReplayedAsync() {
    var fake = new ReplayingFakeStore();

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions { EnableGenerationReplay = false });

    await Assert.That(fake.ReplayCalls).IsEmpty()
      .Because("the replay after a deploy is part of the generation replay, and its switch turns both off");
  }

  [Test]
  public async Task AReplayThatFails_IsLogged_AndRecoveryRunsOnAsync() {
    var fake = new ReplayingFakeStore { ReplayThrows = true };
    var entry = _entry(CURRENT, recoveryAttempts: 0);
    fake.Batches.Enqueue([entry]);

    var worker = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(fake.HoldCalls).IsEquivalentTo([entry.DeadLetterId])
      .Because("a failed sweep never stops the scan loop");
    await Assert.That(worker.TotalGenerationReplays).IsEqualTo(0L);
  }

  [Test]
  public async Task AServiceWithoutTheReplay_ReplaysNothing_AndRecoveryRunsOnAsync() {
    // The interface's default replay answers 0, as a recovery service written before #3220 does.
    var fake = new FakeStore();
    var entry = _entry(EARLIER, recoveryAttempts: 0);
    fake.Batches.Enqueue([entry]);

    var worker = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions());

    await Assert.That(worker.TotalGenerationReplays).IsEqualTo(0L);
    await Assert.That(fake.RecoverCalls).IsEquivalentTo([entry.DeadLetterId])
      .Because("a row of an earlier build still gets its one attempt whoever made it due");
  }

  // ===== A message of a later version (#3375) =====

  /// <summary>Whatever the build before this one was: the version decides, not that a deploy happened.</summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AtStartup_WhatWaitedForAVersionThisBuildHas_IsReleasedAsync(bool replaysMissingRegistrations) {
    MessageContracts.Registered.Register(typeof(ReleasedOrder), 2, "sales/released");
    MessageContracts.Registered.Register(typeof(ReleasedOrderNow), 3, "sales/released");
    MessageContracts.Registered.Register(typeof(RenamedOnly), 1, "sales/renamed-only");
    var fake = new ReplayingFakeStore { ReleaseReturn = 4 };

    var worker = await _startAndScanOnceAsync(fake,
      new DeadLetterRecoveryOptions { GenerationReplayStaggerMinutes = 17, ReplayMissingRegistrationsAfterDeploy = replaysMissingRegistrations });

    var (generation, reads, stagger) = fake.ReleaseCalls.Single();
    await Assert.That((generation, stagger)).IsEqualTo((CURRENT, 17));
    await Assert.That(reads.Where(r => r.Key.StartsWith("sales/", StringComparison.Ordinal))).IsEquivalentTo([new MessageContract("sales/released", 3)])
      .Because("each message is named once, with the latest version here, and nothing waits for a first version");
    await Assert.That(worker.TotalGenerationReplays).IsEqualTo(4L);
  }

  [Test]
  [Arguments(EARLIER, 0, true)]
  [Arguments(EARLIER, 1, false)]
  [Arguments(CURRENT, 0, false)]
  public async Task ARowThatWaitedForAVersion_IsGivenOneAttempt_OnABuildOtherThanItsOwnAsync(string generation, int attempts, bool isTried) {
    var fake = new FakeStore();
    var entry = _entry(generation, attempts) with { FailureReason = MessageFailureReason.WrittenByALaterVersion };
    fake.Batches.Enqueue([entry]);

    _ = await _startAndScanOnceAsync(fake, new DeadLetterRecoveryOptions { ReplayMissingRegistrationsAfterDeploy = false });

    await Assert.That(fake.RecoverCalls.Count).IsEqualTo(isTried ? 1 : 0);
    await Assert.That(fake.HoldCalls.Count).IsEqualTo(isTried ? 0 : 1);
  }

  private sealed record ReleasedOrder : IEvent;
  private sealed record ReleasedOrderNow : IEvent;
  private sealed record RenamedOnly : IEvent;

  // ===== Helpers =====

  private static DeadLetterEntry _entry(string generation, int recoveryAttempts) => new(
    DeadLetterId: (Guid)TrackedGuid.New(),
    SourceTable: DeadLetterSourceTable.OUTBOX,
    SourceId: (Guid)TrackedGuid.New(),
    StreamId: null,
    MessageType: "Upstream.Contracts.OrderPlaced, Upstream.Contracts",
    FailureReason: MessageFailureReason.SerializerRegistrationMissing,
    AttemptsWhenDlq: 1,
    DeadLetteredAt: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
    RecoveryStatus: DeadLetterRecoveryStatus.Pending,
    RecoveryAttempts: recoveryAttempts,
    Generation: generation);

  private static async Task<DeadLetterRecoveryWorker> _startAndScanOnceAsync(FakeStore fake, DeadLetterRecoveryOptions options) {
    options.ScanIntervalMinutes = 60;
    options.AutoCanaryOnNewGeneration = false;
    var services = new ServiceCollection();
    services.AddSingleton<IDeadLetterRecoveryService>(fake);
    services.AddSingleton<IEventTypeProvider>(NullEventTypeProvider.Instance);
    services.AddSingleton<IDeadLetterRecoveryPolicy>(new DefaultDeadLetterRecoveryPolicy(Options.Create(options)));
    await using var provider = services.BuildServiceProvider();
    var worker = new DeadLetterRecoveryWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options),
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      generationProvider: new FixedGeneration(CURRENT),
      logger: NullLogger<DeadLetterRecoveryWorker>.Instance,
      notificationListener: new NoOpWorkNotificationListener());
    var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnScanCompleted += () => scanned.TrySetResult();
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await scanned.Task.WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
    return worker;
  }

  private sealed class FixedGeneration(string generation) : IGenerationProvider {
    public string GetGeneration() => generation;
  }

  /// <summary>A recovery service with the replay after a deploy, recording each call.</summary>
  private sealed class ReplayingFakeStore : FakeStore, IDeadLetterRecoveryService {
    public List<(string Generation, IReadOnlyList<MessageFailureReason> Reasons, int Stagger)> ReplayCalls { get; } = [];
    public int ReplayReturn { get; init; }
    public List<(string Generation, IReadOnlyCollection<MessageContract> Reads, int Stagger)> ReleaseCalls { get; } = [];
    public int ReleaseReturn { get; init; }

    public Task<int> ReleaseReadableAsync(
        string currentGeneration, IReadOnlyCollection<MessageContract> reads, int staggerMinutes, CancellationToken ct = default) {
      ReleaseCalls.Add((currentGeneration, reads, staggerMinutes));
      return Task.FromResult(ReleaseReturn);
    }
    public bool ReplayThrows { get; init; }

    public Task<int> ReplayHeldForGenerationAsync(
        string currentGeneration, IReadOnlyList<MessageFailureReason> reasons, int staggerMinutes, CancellationToken ct = default) {
      if (ReplayThrows) {
        throw new InvalidOperationException("simulated replay failure");
      }
      ReplayCalls.Add((currentGeneration, reasons, staggerMinutes));
      return Task.FromResult(ReplayReturn);
    }
  }

  /// <summary>The recovery service, recording what the worker asked of it. It keeps the interface's default replay.</summary>
  private class FakeStore : IDeadLetterRecoveryService {
    public Queue<List<DeadLetterEntry>> Batches { get; } = new();
    public List<Guid> RecoverCalls { get; } = [];
    public List<Guid> HoldCalls { get; } = [];

    public Task<IReadOnlyList<DeadLetterEntry>> FetchDueAsync(int maxCount, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<DeadLetterEntry>>(Batches.Count > 0 ? Batches.Dequeue() : []);
    public Task<bool> RecoverAsync(Guid deadLetterId, CancellationToken ct = default) {
      RecoverCalls.Add(deadLetterId);
      return Task.FromResult(true);
    }
    public Task MarkHoldingAsync(Guid deadLetterId, CancellationToken ct = default) {
      HoldCalls.Add(deadLetterId);
      return Task.CompletedTask;
    }
    public Task MarkPermanentlyFailedAsync(Guid deadLetterId, CancellationToken ct = default) => Task.CompletedTask;
    public Task MarkDiscardedAsync(Guid deadLetterId, string note, CancellationToken ct = default) => Task.CompletedTask;
    public Task ScheduleNextAttemptAsync(Guid deadLetterId, DateTimeOffset nextAt, CancellationToken ct = default) => Task.CompletedTask;
    public Task<int> ResetForGenerationAsync(string currentGeneration, int staggerMinutes, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<IReadOnlyList<UnstackedDeadLetter>> FetchUnstackedAsync(int maxCount, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<UnstackedDeadLetter>>([]);
    public Task<int> RecordStacksAsync(IReadOnlyList<(Guid, Whizbang.Core.DeadLetters.StackIdentity)> entries, CancellationToken ct = default) =>
      Task.FromResult(entries.Count);
    public Task<int> PruneStackHistoryAsync(int retentionDays, CancellationToken ct = default) => Task.FromResult(0);
    public Task RecordStackAsync(Guid deadLetterId, Whizbang.Core.DeadLetters.StackIdentity stack, CancellationToken ct = default) =>
      Task.CompletedTask;
    public Task<int> BeginTrickleWaveAsync(string fingerprint, string generation, int waveSize, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<int> CountWaveRequarantinesAsync(string fingerprint, string generation, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<int> PurgeUndeliverableHeldAsync(CancellationToken ct = default) => Task.FromResult(0);
    public Task<IReadOnlyList<HeldCohort>> ListHeldCohortsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<HeldCohort>>([]);
    public Task<int> BeginCanaryProbesAsync(string fingerprint, string generation, int probeSize, int generationBudget, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<CanaryVerdict> EvaluateCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) =>
      Task.FromResult(new CanaryVerdict(CanaryVerdictKind.Pass, 0, 0, 0));
    public Task<int> ReleaseHeldCohortAsync(string fingerprint, TimeSpan stagger, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<IReadOnlyList<string>> GetPassedCampaignFingerprintsAsync(string generation, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<string>>([]);
  }
}
