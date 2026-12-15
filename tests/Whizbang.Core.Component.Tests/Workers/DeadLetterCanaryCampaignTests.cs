// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Workers;

#pragma warning disable CA1707 // test method underscores

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// <para>Locks the startup held-cohort campaign (P1 of plans/dlq-stack-intelligence.md).
/// The scenario it exists for: a mass dead-letter event ends with tens of thousands of rows
/// in HeldForReview; the bug gets fixed; an operator sets
/// <c>Whizbang__DeadLetterRecovery__RetryHeldOnStartup=Canary</c> and restarts. Probes go
/// first, the cohort releases only when every probe recovers, release is staggered
/// eligibility drained by the normal paced scans — and a Mixed verdict is REPORTED, never
/// auto-released, because a cohort spanning 34 message types (observed 2026-09-03) can
/// genuinely split.</para>
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/DeadLetterRecoveryWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IDeadLetterRecoveryService.cs</code-under-test>
[Category("Shard2")]
public sealed class DeadLetterCanaryCampaignTests {

  // ==========================================================================
  // Fake campaign surface — records every call, scripts every verdict.
  // ==========================================================================
  private sealed class CampaignFake : IDeadLetterRecoveryService {
    public List<string> CallOrder { get; } = [];
    public int PurgeCalls;
    public int PurgeReturn { get; set; }
    // Defaults false so every existing test's purge behaves exactly as before.
    public bool PurgeShouldThrow { get; set; }
    // Blocks the purge call indefinitely (respecting ct) so a test can cancel the worker while
    // the startup held-cohort campaign is genuinely in flight, rather than racing a sleep.
    public bool BlockPurgeUntilCanceled { get; set; }
    // Raised when the purge is ENTERED, before it starts waiting: it proves the campaign reached the
    // purge, not that the worker is suspended on it. A test that cancels on this signal from another
    // thread can cancel before the wait begins, so the purge, the campaign and the worker's await on
    // it all complete synchronously. A test that needs the worker suspended drives ExecuteAsync on
    // its own thread (ExecutableWorker.ExecuteDirectlyAsync) and cancels after it returns.
    public TaskCompletionSource PurgeStartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<HeldCohort> Cohorts { get; set; } = [];
    public List<(string Fp, string Gen, int Size)> BeginCalls { get; } = [];
    public Func<string, int> BeginReturns { get; set; } = _ => 10;
    public ConcurrentDictionary<string, Queue<CanaryVerdict>> Verdicts { get; } = new();
    public List<(string Fp, string Gen)> EvaluateCalls { get; } = [];
    public List<(string Fp, TimeSpan Stagger)> ReleaseCalls { get; } = [];

    private readonly ConcurrentDictionary<int, TaskCompletionSource> _evalSignals = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _fetchSignals = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _releaseSignals = new();
    private int _evalCount;
    private int _fetchCount;
    private int _releaseCount;
    public Task EvaluateSignal(int ordinal) => _sig(_evalSignals, ordinal);
    public Task FetchSignal(int ordinal) => _sig(_fetchSignals, ordinal);
    public Task ReleaseSignal(int ordinal) => _sig(_releaseSignals, ordinal);
    private static Task _sig(ConcurrentDictionary<int, TaskCompletionSource> d, int o) =>
      d.GetOrAdd(o, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    private static void _fire(ConcurrentDictionary<int, TaskCompletionSource> d, int o) =>
      d.GetOrAdd(o, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    // #3080: the rows the first fetch returns (empty by default, as every existing test expects), and what the scan did
    // with them.
    public List<DeadLetterEntry> Due { get; set; } = [];
    public List<Guid> Recovered { get; } = [];
    public List<Guid> Held { get; } = [];
    public Task<IReadOnlyList<DeadLetterEntry>> FetchDueAsync(int maxCount, CancellationToken ct = default) {
      var due = Due;
      Due = [];
      _fire(_fetchSignals, Interlocked.Increment(ref _fetchCount));
      return Task.FromResult<IReadOnlyList<DeadLetterEntry>>(due);
    }
    public Task<bool> RecoverAsync(Guid deadLetterId, CancellationToken ct = default) {
      lock (Recovered) { Recovered.Add(deadLetterId); }
      return Task.FromResult(true);
    }
    public Task MarkHoldingAsync(Guid deadLetterId, CancellationToken ct = default) {
      lock (Held) { Held.Add(deadLetterId); }
      return Task.CompletedTask;
    }
    // #3080: the campaigns the store lists as unresolved; null (the default) is a store that cannot list them, which every
    // existing test is.
    public List<CanaryCampaign>? Unresolved { get; set; }
    public List<(string Fp, string Gen)> AbandonCalls { get; } = [];
    public Task<IReadOnlyList<CanaryCampaign>?> ListUnresolvedCampaignsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<CanaryCampaign>?>(Unresolved is null ? null : [.. Unresolved]);
    public Task<bool> AbandonCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) {
      lock (AbandonCalls) { AbandonCalls.Add((fingerprint, generation)); }
      Unresolved?.RemoveAll(c => c.Fingerprint == fingerprint && c.Generation == generation);
      return Task.FromResult(AbandonReturns);
    }
    // False is another worker having closed the campaign first.
    public bool AbandonReturns { get; set; } = true;
    public Task MarkPermanentlyFailedAsync(Guid deadLetterId, CancellationToken ct = default) => Task.CompletedTask;
    public Task MarkDiscardedAsync(Guid deadLetterId, string note, CancellationToken ct = default) => Task.CompletedTask;
    public Task ScheduleNextAttemptAsync(Guid deadLetterId, DateTimeOffset nextAt, CancellationToken ct = default) => Task.CompletedTask;
    public int GenerationReplayReturn { get; set; }
    public Task<int> ResetForGenerationAsync(string currentGeneration, int staggerMinutes, CancellationToken ct = default) =>
      Task.FromResult(GenerationReplayReturn);

    public List<UnstackedDeadLetter> Unstacked { get; set; } = [];
    public List<(Guid Id, string Hash)> RecordedStacks { get; } = [];
    public Task<IReadOnlyList<UnstackedDeadLetter>> FetchUnstackedAsync(int maxCount, CancellationToken ct = default) {
      var batch = Unstacked.Take(maxCount).ToList();
      Unstacked = [.. Unstacked.Skip(maxCount)];
      return Task.FromResult<IReadOnlyList<UnstackedDeadLetter>>(batch);
    }
    public Task RecordStackAsync(Guid deadLetterId, Whizbang.Core.DeadLetters.StackIdentity stack, CancellationToken ct = default) {
      lock (RecordedStacks) { RecordedStacks.Add((deadLetterId, stack.SequenceHash)); }
      return Task.CompletedTask;
    }
    public List<int> PruneCalls { get; } = [];
    public int RecordStacksBatchCount { get; private set; }
    public Task<int> RecordStacksAsync(IReadOnlyList<(Guid, Whizbang.Core.DeadLetters.StackIdentity)> entries, CancellationToken ct = default) {
      RecordStacksBatchCount++;
      lock (RecordedStacks) { foreach (var e in entries) { RecordedStacks.Add((e.Item1, e.Item2.SequenceHash)); } }
      return Task.FromResult(entries.Count);
    }
    // Defaults 0 so every existing test (which only checks the call happened) sees the same
    // "nothing pruned" result as before.
    public int PruneReturnValue { get; set; }
    public Task<int> PruneStackHistoryAsync(int retentionDays, CancellationToken ct = default) {
      lock (PruneCalls) { PruneCalls.Add(retentionDays); }
      return Task.FromResult(PruneReturnValue);
    }

    public async Task<int> PurgeUndeliverableHeldAsync(CancellationToken ct = default) {
      if (PurgeShouldThrow) { throw new InvalidOperationException("simulated purge failure"); }
      if (BlockPurgeUntilCanceled) {
        PurgeStartedSignal.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
      }
      Interlocked.Increment(ref PurgeCalls);
      lock (CallOrder) { CallOrder.Add("purge"); }
      return PurgeReturn;
    }
    public Task<IReadOnlyList<HeldCohort>> ListHeldCohortsAsync(CancellationToken ct = default) {
      lock (CallOrder) { CallOrder.Add("list"); }
      return Task.FromResult<IReadOnlyList<HeldCohort>>([.. Cohorts]);
    }
    public List<int> BudgetsSeen { get; } = [];
    public Task<int> BeginCanaryProbesAsync(string fingerprint, string generation, int probeSize, int generationBudget, CancellationToken ct = default) {
      lock (CallOrder) { CallOrder.Add($"begin:{fingerprint}"); }
      lock (BeginCalls) { BeginCalls.Add((fingerprint, generation, probeSize)); }
      lock (BudgetsSeen) { BudgetsSeen.Add(generationBudget); }
      return Task.FromResult(BeginReturns(fingerprint));
    }
    public Task<CanaryVerdict> EvaluateCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) {
      lock (EvaluateCalls) { EvaluateCalls.Add((fingerprint, generation)); }
      var verdict = Verdicts.TryGetValue(fingerprint, out var q) && q.Count > 0
        ? q.Dequeue()
        : new CanaryVerdict(CanaryVerdictKind.Pending, 0, 0, 1);
      // A terminal verdict persists, so the store no longer lists the campaign as unresolved.
      if (verdict.Kind != CanaryVerdictKind.Pending) {
        Unresolved?.RemoveAll(c => c.Fingerprint == fingerprint && c.Generation == generation);
      }
      _fire(_evalSignals, Interlocked.Increment(ref _evalCount));
      return Task.FromResult(verdict);
    }
    public Task<int> ReleaseHeldCohortAsync(string fingerprint, TimeSpan stagger, CancellationToken ct = default) {
      lock (ReleaseCalls) { ReleaseCalls.Add((fingerprint, stagger)); }
      _fire(_releaseSignals, Interlocked.Increment(ref _releaseCount));
      return Task.FromResult(100);
    }
    public Queue<int> TrickleWaveReturns { get; } = new();
    public List<(string Fp, int Size)> TrickleWaves { get; } = [];
    public Queue<int> WaveRequarantineReturns { get; } = new();
    private int _waveCount;
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _waveSignals = new();
    public Task WaveSignal(int ordinal) => _sig(_waveSignals, ordinal);
    public Task<int> BeginTrickleWaveAsync(string fingerprint, string generation, int waveSize, CancellationToken ct = default) {
      lock (TrickleWaves) { TrickleWaves.Add((fingerprint, waveSize)); }
      var result = TrickleWaveReturns.Count > 0 ? TrickleWaveReturns.Dequeue() : 0;
      _fire(_waveSignals, Interlocked.Increment(ref _waveCount));
      return Task.FromResult(result);
    }
    public Task<int> CountWaveRequarantinesAsync(string fingerprint, string generation, CancellationToken ct = default) =>
      Task.FromResult(WaveRequarantineReturns.Count > 0 ? WaveRequarantineReturns.Dequeue() : 0);
    public Task<IReadOnlyList<string>> GetPassedCampaignFingerprintsAsync(string generation, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<string>>([]);
  }

  [Test]
  public async Task NewGeneration_AutoCanaries_EvenWithTheFlagOffAsync() {
    // The deploy-triggered path: generation replay found rows from an older build, and
    // AutoCanaryOnNewGeneration (default true) runs the canary campaign without any
    // operator flag — bugs fixed by deploys self-heal their cohorts.
    var svc = new CampaignFake { Cohorts = [new("fp-auto", 100, 2)], GenerationReplayReturn = 5 };
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.EnableGenerationReplay = true;
    var (worker, _, _, _) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.BeginCalls.Count).IsEqualTo(1)
      .Because("held rows are evidence about an OLD build; a new generation re-tests the "
             + "hypothesis with probes, automatically, at probe cost not storm cost");
  }

  [Test]
  public async Task NewGeneration_AutoCanaryOptOut_StaysInertAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-auto", 100, 2)], GenerationReplayReturn = 5 };
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.EnableGenerationReplay = true;
    opts.AutoCanaryOnNewGeneration = false;
    var (worker, _, _, _) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.BeginCalls.Count).IsEqualTo(0);
  }

  [Test]
  public async Task BudgetExhaustedCohort_IsLogged_NotProbedAgainAsync() {
    // BeginCanaryProbesAsync returning -1 = the store says this cohort has failed its
    // campaigns on GenerationBudget distinct generations — permanently pending operator.
    var svc = new CampaignFake { Cohorts = [new("fp-spent", 100, 1)], BeginReturns = _ => -1 };
    var (worker, _, logs, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.EvaluateCalls.Count).IsEqualTo(0)
      .Because("a budget-exhausted cohort has no live campaign to evaluate");
    var warned = logs.GetSnapshot().Any(r => r.Level == LogLevel.Warning
      && r.Message.Contains("fp-spent", StringComparison.Ordinal)
      && r.Message.Contains("generation budget", StringComparison.OrdinalIgnoreCase));
    await Assert.That(warned).IsTrue()
      .Because("permanent-pending-operator is an operator decision point and must be SAID");
  }

  private static DeadLetterRecoveryWorker _buildWith(
      DeadLetterRecoveryOptions options, IDeadLetterRecoveryService svc) {
    var services = new ServiceCollection();
    services.AddFakeLogging();
    services.AddSingleton(svc);
    services.AddSingleton<IDeadLetterRecoveryPolicy>(
      new DefaultDeadLetterRecoveryPolicy(Options.Create(new DeadLetterRecoveryOptions())));
    var provider = services.BuildServiceProvider();
    return new DeadLetterRecoveryWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options),
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      generationProvider: new Gen(),
      logger: provider.GetRequiredService<ILogger<DeadLetterRecoveryWorker>>(),
      notificationListener: new NoOpWorkNotificationListener());
  }

  [Test]
  public async Task FailedRecovery_BacksOffExponentially_PerAttemptAsync() {
    // Throttled policy: 30-minute cooldown, budget 3. At recovery_attempts=2 the backoff
    // is 30 x 2^2 = 120 minutes — exponential, not metronomic — and capped at 24 hours.
    var entry = new DeadLetterEntry(
      DeadLetterId: Guid.NewGuid(), SourceTable: "wh_inbox", SourceId: Guid.NewGuid(),
      StreamId: null, MessageType: "T.A", FailureReason: MessageFailureReason.Throttled,
      AttemptsWhenDlq: 1, DeadLetteredAt: DateTimeOffset.UtcNow,
      RecoveryStatus: DeadLetterRecoveryStatus.Pending, RecoveryAttempts: 2,
      Generation: "g/1");
    var svc = new FailingRecoveryFake(entry);
    var worker = _buildWith(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.Scheduled.Task.WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var delay = svc.ScheduledAt!.Value - DateTimeOffset.UtcNow;
    await Assert.That(delay > TimeSpan.FromMinutes(100)).IsTrue()
      .Because("Throttled policy cooldown is 30 minutes; attempt 2 backs off 30 x 2^2 = 120 "
             + "minutes (less test runtime) — exponential, not metronomic");
    await Assert.That(delay < TimeSpan.FromHours(25)).IsTrue()
      .Because("and the backoff is capped at 24 hours so a row can never schedule itself "
             + "into next month");
  }

  private sealed class FailingRecoveryFake(DeadLetterEntry entry) : IDeadLetterRecoveryService {
    public Task<IReadOnlyList<string>> GetPassedCampaignFingerprintsAsync(string generation, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<string>>([]);
    private bool _served;
    public TaskCompletionSource Scheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public DateTimeOffset? ScheduledAt { get; private set; }
    public Task<IReadOnlyList<DeadLetterEntry>> FetchDueAsync(int maxCount, CancellationToken ct = default) {
      if (_served) { return Task.FromResult<IReadOnlyList<DeadLetterEntry>>([]); }
      _served = true;
      return Task.FromResult<IReadOnlyList<DeadLetterEntry>>([entry]);
    }
    public Task<bool> RecoverAsync(Guid deadLetterId, CancellationToken ct = default) =>
      throw new InvalidOperationException("recovery fails — the point of this fake");
    public Task MarkHoldingAsync(Guid deadLetterId, CancellationToken ct = default) => Task.CompletedTask;
    public Task MarkPermanentlyFailedAsync(Guid deadLetterId, CancellationToken ct = default) => Task.CompletedTask;
    public Task MarkDiscardedAsync(Guid deadLetterId, string note, CancellationToken ct = default) => Task.CompletedTask;
    public Task ScheduleNextAttemptAsync(Guid deadLetterId, DateTimeOffset nextAt, CancellationToken ct = default) {
      ScheduledAt = nextAt;
      Scheduled.TrySetResult();
      return Task.CompletedTask;
    }
    public int GenerationReplayReturn { get; }
    public Task<int> ResetForGenerationAsync(string currentGeneration, int staggerMinutes, CancellationToken ct = default) =>
      Task.FromResult(GenerationReplayReturn);
    public Task<int> PurgeUndeliverableHeldAsync(CancellationToken ct = default) => Task.FromResult(0);
    public Task<IReadOnlyList<HeldCohort>> ListHeldCohortsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<HeldCohort>>([]);
    public Task<int> BeginCanaryProbesAsync(string fingerprint, string generation, int probeSize, int generationBudget, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<CanaryVerdict> EvaluateCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) =>
      Task.FromResult(new CanaryVerdict(CanaryVerdictKind.Pass, 0, 0, 0));
    public Task<int> ReleaseHeldCohortAsync(string fingerprint, TimeSpan stagger, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<IReadOnlyList<UnstackedDeadLetter>> FetchUnstackedAsync(int maxCount, CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyList<UnstackedDeadLetter>>([]);
    public Task RecordStackAsync(Guid deadLetterId, Whizbang.Core.DeadLetters.StackIdentity stack, CancellationToken ct = default) =>
      Task.CompletedTask;
    public Task<int> RecordStacksAsync(IReadOnlyList<(Guid, Whizbang.Core.DeadLetters.StackIdentity)> entries, CancellationToken ct = default) => Task.FromResult(entries.Count);
    public Task<int> PruneStackHistoryAsync(int retentionDays, CancellationToken ct = default) => Task.FromResult(0);
    public Task<int> BeginTrickleWaveAsync(string fingerprint, string generation, int waveSize, CancellationToken ct = default) =>
      Task.FromResult(0);
    public Task<int> CountWaveRequarantinesAsync(string fingerprint, string generation, CancellationToken ct = default) =>
      Task.FromResult(0);
  }

  [Test]
  public async Task MixedVerdict_EntersTrickle_WavesDoubleWhileCleanAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-mix", 500, 3)] };
    svc.Verdicts["fp-mix"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Mixed, 4, 3, 0)]);
    svc.TrickleWaveReturns.Enqueue(7);   // wave 1: size 7 released
    svc.TrickleWaveReturns.Enqueue(14);  // wave 2: doubled
    svc.WaveRequarantineReturns.Enqueue(0); // wave 1 clean
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.WaveSignal(1).WaitAsync(_timeout);   // Mixed -> first wave same scan
    bell.Ring();
    await svc.WaveSignal(2).WaitAsync(_timeout);   // clean -> second wave next scan
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    List<(string, int)> waves;
    lock (svc.TrickleWaves) { waves = [.. svc.TrickleWaves]; }
    // At least two: a straggler scan after the second wave may legally record another
    // (empty) wave call before cancellation — the invariant is the doubling, not the
    // absence of further scans.
    await Assert.That(waves.Count).IsGreaterThanOrEqualTo(2);
    await Assert.That(waves[0].Item2).IsEqualTo(7)
      .Because("the first wave is probe-sized — a Mixed cohort earns trust in doublings, "
             + "not in one blind release");
    await Assert.That(waves[1].Item2).IsEqualTo(14)
      .Because("a clean wave doubles the next — AIMD-shaped progressive rollout");
  }

  [Test]
  public async Task DirtyWave_HaltsTheTrickle_AndReportsAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-mix", 500, 3)] };
    svc.Verdicts["fp-mix"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Mixed, 4, 3, 0)]);
    svc.TrickleWaveReturns.Enqueue(7);
    svc.WaveRequarantineReturns.Enqueue(3); // wave washes back
    var (worker, _, logs, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.WaveSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(3).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    List<(string, int)> waves;
    lock (svc.TrickleWaves) { waves = [.. svc.TrickleWaves]; }
    await Assert.That(waves.Count).IsEqualTo(1)
      .Because("a dirty wave halts the trickle — the remainder stays held rather than "
             + "feeding a failure at doubling volume");
    var warned = logs.GetSnapshot().Any(r => r.Level == LogLevel.Warning
      && r.Message.Contains("fp-mix", StringComparison.Ordinal)
      && r.Message.Contains("halted", StringComparison.OrdinalIgnoreCase));
    await Assert.That(warned).IsTrue();
  }

  [Test]
  public async Task DrainedTrickle_CompletesTheCohortAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-mix", 10, 1)] };
    svc.Verdicts["fp-mix"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Mixed, 4, 3, 0)]);
    svc.TrickleWaveReturns.Enqueue(7);
    svc.TrickleWaveReturns.Enqueue(0);   // nothing left: drained
    svc.WaveRequarantineReturns.Enqueue(0);
    var (worker, _, logs, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    // The empty wave and the drained entry are made in one scan; its end is the signal. Waiting for a third fetch
    // instead depended on how the worker coalesced the rings: when the first ring came before the scan loop's wake set
    // lowered it, no third scan was asked for and the test waited out the one-minute backstop on every run (#2733).
    var drainedScanEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnScanCompleted += () => {
      lock (svc.TrickleWaves) {
        if (svc.TrickleWaves.Count >= 2) {
          drainedScanEnded.TrySetResult();
        }
      }
    };
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.WaveSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await drainedScanEnded.Task.WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var done = logs.GetSnapshot().Any(r => r.Message.Contains("fp-mix", StringComparison.Ordinal)
      && r.Message.Contains("drained", StringComparison.OrdinalIgnoreCase));
    await Assert.That(done).IsTrue()
      .Because("an empty wave means the Mixed cohort fully released through clean waves — "
             + "the campaign closes with its outcome said");
  }

  private sealed class Bell : Whizbang.Core.Notifications.IWorkNotificationListener {
    public bool IsHealthy => true;
    public DateTimeOffset? LastSignalAt => null;
    private Action<Whizbang.Core.Notifications.WorkSignalCategory>? _onSignal;
    public event Action<Whizbang.Core.Notifications.WorkSignalCategory>? OnSignal {
      add { _onSignal += value; }
      remove { _onSignal -= value; }
    }
    public event Action<bool>? OnHealthChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public void Ring() => _onSignal?.Invoke(Whizbang.Core.Notifications.WorkSignalCategory.DeadLetterReady);
  }

  private sealed class Gen : IGenerationProvider {
    public string GetGeneration() => "build/9.9.9";
  }

  // Generous: these are completion signals that resolve in milliseconds when healthy —
  // the ceiling exists only so a genuine hang fails rather than deadlocks, and a saturated
  // parallel suite host must not be able to starve past it.
  private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(90);

  /// <summary>
  /// The worker with its <c>ExecuteAsync</c> callable directly. <c>StartAsync</c> runs the body on a pool thread
  /// (.NET 10), so the test cannot know where the body is when it acts. Called directly, the body runs on the
  /// test's own thread until its first real suspension and only then returns its task: a pending task proves the
  /// body is suspended at an await, with nothing racing it.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The logger is handed to the base worker, whose constructor takes ILogger<DeadLetterRecoveryWorker>; the subclass only exposes ExecuteAsync and logs nothing itself.")]
  private sealed class ExecutableWorker(
      IServiceScopeFactory scopeFactory,
      IOptions<DeadLetterRecoveryOptions> options,
      IOptions<StreamIntegrityOptions> integrityOptions,
      IGenerationProvider generationProvider,
      ILogger<DeadLetterRecoveryWorker> logger,
      IWorkNotificationListener notificationListener)
      : DeadLetterRecoveryWorker(scopeFactory, options, integrityOptions, generationProvider, logger,
          notificationListener: notificationListener) {
    public Task ExecuteDirectlyAsync(CancellationToken stoppingToken) => ExecuteAsync(stoppingToken);
  }

  private static (ExecutableWorker Worker, CampaignFake Svc, FakeLogCollector Logs, Bell Bell) _build(
      DeadLetterRecoveryOptions options, CampaignFake? svc = null) {
    svc ??= new CampaignFake();
    var bell = new Bell();
    var services = new ServiceCollection();
    services.AddFakeLogging();
    services.AddSingleton<IDeadLetterRecoveryService>(svc);
    services.AddSingleton<IDeadLetterRecoveryPolicy>(
      new DefaultDeadLetterRecoveryPolicy(Options.Create(new DeadLetterRecoveryOptions())));
    var provider = services.BuildServiceProvider();
    var worker = new ExecutableWorker(
      provider.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(options),
      Options.Create(new StreamIntegrityOptions()),
      new Gen(),
      provider.GetRequiredService<ILogger<DeadLetterRecoveryWorker>>(),
      bell);
    return (worker, svc, provider.GetFakeLogCollector(), bell);
  }

  private static DeadLetterRecoveryOptions _opts(RetryHeldOnStartupMode mode) => new() {
    ScanIntervalMinutes = 1,
    EnableGenerationReplay = false,
    WaitForIdle = false,
    RetryHeldOnStartup = mode,
    CanaryProbeSize = 7,
    ReleaseStaggerMinutes = 45,
  };

  // ==========================================================================
  // #3080: a campaign concludes, across reasons with no attempts and across deploys
  // ==========================================================================

  private static DeadLetterEntry _heldRow(MessageFailureReason reason, int attempts = 0) => new(
    DeadLetterId: Guid.CreateVersion7(), SourceTable: DeadLetterSourceTable.OUTBOX, SourceId: Guid.CreateVersion7(),
    StreamId: Guid.CreateVersion7(), MessageType: "Probe.Event", FailureReason: reason, AttemptsWhenDlq: 1,
    DeadLetteredAt: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), RecoveryStatus: DeadLetterRecoveryStatus.Pending,
    RecoveryAttempts: attempts,
    Generation: "build/9.9.9", ErrorFingerprint: "fp-aaa");

  /// <summary>
  /// A probe returns to Pending with no attempts, and a reason whose rule allows none (an archived stream) made the
  /// exhaustion check re-hold it before it ever ran, so the campaign never concluded. A probe gets its one attempt; a row
  /// of the same reason that is not a probe is still held, as its rule says.
  /// </summary>
  [Test]
  public async Task AProbeOfAZeroAttemptReason_IsRedrivenOnceAsync() {
    var probe = _heldRow(MessageFailureReason.StreamArchived);
    var notAProbe = _heldRow(MessageFailureReason.StreamArchived);
    var spentProbe = _heldRow(MessageFailureReason.StreamArchived, attempts: 1);
    var svc = new CampaignFake {
      Due = [probe, notAProbe, spentProbe],
      Unresolved = [new("fp-aaa", "build/9.9.9", [probe.DeadLetterId, spentProbe.DeadLetterId])],
    };
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    // The second scan's fetch proves the first scan finished with every row it fetched.
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.Recovered).IsEquivalentTo([probe.DeadLetterId])
      .Because("a probe is the campaign's evidence, so it runs once whatever its reason's attempts");
    await Assert.That(svc.Held).IsEquivalentTo([notAProbe.DeadLetterId, spentProbe.DeadLetterId])
      .Because("a row that is not a probe keeps its rule, and a probe that has had its one attempt is held");
  }

  /// <summary>
  /// A campaign was evaluated only by a process of the generation that started it, so a deploy orphaned it, Pending
  /// forever. Every unresolved campaign is now evaluated by its own generation: one whose probes recovered concludes and
  /// releases its cohort, and one still pending from a generation no longer running is closed as abandoned.
  /// </summary>
  [Test]
  public async Task APendingCampaignOfAnEarlierGeneration_IsEvaluatedOrClosedAsync() {
    var svc = new CampaignFake {
      Unresolved = [new("fp-passed", "build/1.0.0", []), new("fp-stuck", "build/1.0.0", [])],
    };
    svc.Verdicts["fp-passed"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Pass, 3, 0, 0)]);
    svc.Verdicts["fp-stuck"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Pending, 0, 0, 3)]);
    var (worker, _, logs, bell) = _build(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    // The second scan's fetch proves the first scan finished with every row it fetched.
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.EvaluateCalls).IsEquivalentTo([("fp-passed", "build/1.0.0"), ("fp-stuck", "build/1.0.0")])
      .Because("each campaign is evaluated by the generation that started it");
    await Assert.That(svc.ReleaseCalls.Select(r => r.Fp)).IsEquivalentTo(["fp-passed"])
      .Because("its probes recovered, so the cohort is released though the generation that started it is gone");
    await Assert.That(svc.AbandonCalls).IsEquivalentTo([("fp-stuck", "build/1.0.0")])
      .Because("nothing of its generation is left to conclude it, so it is closed and retention can take it");
    await Assert.That(logs.GetSnapshot().Any(r => r.Message.Contains("closed as abandoned", StringComparison.Ordinal)
      && r.Message.Contains("fp-stuck", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task ACampaignAnotherWorkerClosedFirst_IsNotReportedAbandonedHereAsync() {
    var svc = new CampaignFake { Unresolved = [new("fp-stuck", "build/1.0.0", [])], AbandonReturns = false };
    var (worker, _, logs, bell) = _build(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.AbandonCalls.Count).IsEqualTo(1);
    await Assert.That(logs.GetSnapshot().Any(r => r.Message.Contains("closed as abandoned", StringComparison.Ordinal))).IsFalse()
      .Because("the worker that closed it says so; this one changed nothing");
  }

  [Test]
  public async Task APendingCampaignOfTheCurrentGeneration_IsEvaluatedAgain_NotAbandonedAsync() {
    var svc = new CampaignFake { Unresolved = [new("fp-aaa", "build/9.9.9", [])] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Pending, 1, 0, 2)]);
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    // The second scan's fetch proves the first scan finished with every row it fetched.
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.EvaluateCalls).IsEquivalentTo([("fp-aaa", "build/9.9.9"), ("fp-aaa", "build/9.9.9")])
      .Because("a pending campaign is evaluated again on every scan until it concludes");
    await Assert.That(svc.AbandonCalls).IsEmpty().Because("its own generation is running and will conclude it");
  }

  [Test]
  public async Task Off_ByDefault_TouchesNoCampaignSurfaceAsync() {
    var (worker, svc, _, _) = _build(_opts(RetryHeldOnStartupMode.Off));
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.PurgeCalls).IsEqualTo(0)
      .Because("Off is the default and must be genuinely inert — held rows are an operator "
             + "decision until an operator sets the mode");
    await Assert.That(svc.BeginCalls.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Canary_Startup_PurgesFirst_ThenProbesEveryCohortAsync() {
    var svc = new CampaignFake {
      Cohorts = [new("fp-aaa", 5000, 3), new("fp-bbb", 200, 1)],
      PurgeReturn = 12,
    };
    var (worker, _, _, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    List<string> order;
    lock (svc.CallOrder) { order = [.. svc.CallOrder]; }
    await Assert.That(order.IndexOf("purge")).IsLessThan(order.IndexOf("list"))
      .Because("the grandfather gate runs first: campaigns must only ever operate on rows "
             + "the machinery can actually re-drive");
    await Assert.That(svc.BeginCalls.Count).IsEqualTo(2);
    await Assert.That(svc.BeginCalls.All(b => b.Gen == "build/9.9.9" && b.Size == 7)).IsTrue()
      .Because("probes carry the build generation (campaign identity) and the configured size");
  }

  [Test]
  public async Task Canary_PassVerdict_ReleasesTheCohort_WithConfiguredStaggerAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Pass, 7, 0, 0)]);
    var (worker, _, _, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.ReleaseSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(1);
    await Assert.That(svc.ReleaseCalls[0].Fp).IsEqualTo("fp-aaa");
    await Assert.That(svc.ReleaseCalls[0].Stagger).IsEqualTo(TimeSpan.FromMinutes(45))
      .Because("release is staggered eligibility — the configured window reaches the store");
  }

  [Test]
  public async Task Canary_FailVerdict_KeepsHeld_AndStopsEvaluatingAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Fail, 0, 7, 0)]);
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.EvaluateSignal(1).WaitAsync(_timeout);
    // Drive one more full scan so a lingering campaign WOULD have been evaluated again.
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(3).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(0)
      .Because("every probe failed — the cohort stays exactly where it was");
    await Assert.That(svc.EvaluateCalls.Count).IsEqualTo(1)
      .Because("a failed campaign is closed, not re-polled forever");
  }

  [Test]
  public async Task Canary_MixedVerdict_ReportsTheSplit_AndNeverReleasesAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Mixed, 4, 3, 0)]);
    var (worker, _, logs, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.EvaluateSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(0)
      .Because("a split cohort auto-released would re-drive the failing half at full "
             + "volume — Mixed is an operator decision by design");
    var warning = logs.GetSnapshot().FirstOrDefault(r => r.Level == LogLevel.Warning
      && r.Message.Contains("fp-aaa", StringComparison.Ordinal));
    await Assert.That(warning is not null).IsTrue()
      .Because("a Mixed verdict nobody hears about is a cohort parked silently — the split "
             + "(succeeded/failed) must be SAID with the fingerprint");
  }

  [Test]
  public async Task Canary_PendingVerdict_IsEvaluatedAgainNextScanAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([
      new(CanaryVerdictKind.Pending, 3, 0, 4),
      new(CanaryVerdictKind.Pass, 7, 0, 0),
    ]);
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.EvaluateSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.ReleaseSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.EvaluateCalls.Count).IsEqualTo(2)
      .Because("outstanding probes mean evaluate again next scan, not verdict-by-timeout");
    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Canary_EvidenceLostVerdict_ReprobesInsteadOfWaitingForeverAsync() {
    // Issue #682: a Pending verdict with NOTHING outstanding and NOTHING counted means the
    // campaign's probe rows were destroyed (retention purge). Waiting for the next scan
    // re-evaluates the same emptiness forever; the worker must re-mint probes so the
    // campaign regains evidence (begin_canary_probes refreshes a probe-less campaign).
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)] };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([
      new(CanaryVerdictKind.Pending, 0, 0, 0),
      new(CanaryVerdictKind.Pass, 2, 0, 0),
    ]);
    var (worker, _, _, bell) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.EvaluateSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.ReleaseSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.BeginCalls.Count).IsEqualTo(2)
      .Because("evidence-lost Pending (0 outstanding, 0 succeeded, 0 failed) must trigger a "
             + "re-probe — the startup Begin plus one refresh — not a silent forever-wait");
    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(1)
      .Because("the refreshed campaign still resolves normally: the follow-up Pass releases");
  }

  [Test]
  public async Task Full_ReleasesEveryCohort_WithoutProbingAsync() {
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3), new("fp-bbb", 200, 1)] };
    var (worker, _, _, _) = _build(_opts(RetryHeldOnStartupMode.Full), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.ReleaseSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.BeginCalls.Count).IsEqualTo(0)
      .Because("Full is the operator's trust shortcut past the verdict");
    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(2);
    await Assert.That(svc.ReleaseCalls.All(r => r.Stagger == TimeSpan.FromMinutes(45))).IsTrue()
      .Because("but never a pacing shortcut: Full keeps the staggered release");
    await Assert.That(svc.PurgeCalls).IsEqualTo(1)
      .Because("the grandfather gate applies to Full too");
  }

  [Test]
  public async Task Scan_BackfillsUnstackedRows_WithTheNormalizerHashAsync() {
    var id = Guid.NewGuid();
    var text = "System.InvalidOperationException: x\n   at A.B.<M>d__1.MoveNext()";
    var svc = new CampaignFake { Unstacked = [new(id, text)] };
    var (worker, _, _, _) = _build(_opts(RetryHeldOnStartupMode.Off), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var expected = Whizbang.Core.DeadLetters.StackNormalizer.Normalize(text)!.SequenceHash;
    List<(Guid, string)> recorded;
    lock (svc.RecordedStacks) { recorded = [.. svc.RecordedStacks]; }
    await Assert.That(recorded.Count).IsEqualTo(1);
    await Assert.That(recorded[0].Item2).IsEqualTo(expected)
      .Because("the backfill uses the SAME normalizer as the inline metric — one "
             + "implementation is the whole point; two would drift and split cohorts");
    await Assert.That(svc.RecordStacksBatchCount).IsGreaterThanOrEqualTo(1)
      .Because("the backfill records the whole batch in one round trip, not one per row");
  }

  [Test]
  public async Task Scan_PrunesStackHistory_WithConfiguredRetentionAsync() {
    var svc = new CampaignFake();
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.StackHistoryRetentionDays = 90;
    var (worker, _, _, _) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    List<int> prunes;
    lock (svc.PruneCalls) { prunes = [.. svc.PruneCalls]; }
    await Assert.That(prunes.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(prunes[0]).IsEqualTo(90)
      .Because("the rolling window is an operator knob, and the configured retention must "
             + "reach the prune — a knob that binds to nothing is scenery");
  }

  [Test]
  public async Task Scan_RetentionDisabled_NeverPrunesAsync() {
    var svc = new CampaignFake();
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.StackHistoryRetentionDays = 0;
    var (worker, _, _, bell) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    bell.Ring();
    await svc.FetchSignal(2).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.PruneCalls.Count).IsEqualTo(0)
      .Because("retention <= 0 disables the rolling cleanup — not one round trip, the log "
             + "is kept forever");
  }

  [Test]
  public async Task Scan_BackfillDisabled_TouchesNothingAsync() {
    var svc = new CampaignFake { Unstacked = [new(Guid.NewGuid(), "boom")] };
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.StackBackfillBatchSize = 0;
    var (worker, _, _, _) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.RecordedStacks.Count).IsEqualTo(0)
      .Because("0 is the off switch, and an off switch that trickles is the config-scenery "
             + "disease this arc exists to kill");
  }

  [Test]
  public async Task Canary_WithNoRecoveryService_WarnsOnce_AndDoesNotThrowAsync() {
    var services = new ServiceCollection();
    services.AddFakeLogging();
    await using var provider = services.BuildServiceProvider();
    var worker = new DeadLetterRecoveryWorker(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(_opts(RetryHeldOnStartupMode.Canary)),
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      generationProvider: new Gen(),
      logger: provider.GetRequiredService<ILogger<DeadLetterRecoveryWorker>>(),
      notificationListener: new NoOpWorkNotificationListener());
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    var logs = provider.GetFakeLogCollector();
    var deadline = Task.Delay(TimeSpan.FromSeconds(10));
    while (!logs.GetSnapshot().Any(r => r.Level == LogLevel.Warning
             && r.Message.Contains("IDeadLetterRecoveryService", StringComparison.Ordinal))) {
      if (deadline.IsCompleted) { break; }
      await Task.Yield();
    }
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var warnings = logs.GetSnapshot().Count(r => r.Level == LogLevel.Warning
      && r.Message.Contains("IDeadLetterRecoveryService", StringComparison.Ordinal));
    await Assert.That(warnings).IsEqualTo(1)
      .Because("a campaign against a host with no recovery service is the same silent-death "
             + "shape the lifecycle hardening closed — said once, then quiet");
  }

  [Test]
  public async Task Canary_ExistingCampaign_IsStillEvaluatedAsync() {
    // Begin returning 0 = a campaign for this (fingerprint, generation) already exists —
    // e.g. the pod restarted mid-campaign. The worker must still evaluate it.
    var svc = new CampaignFake { Cohorts = [new("fp-aaa", 5000, 3)], BeginReturns = _ => 0 };
    svc.Verdicts["fp-aaa"] = new Queue<CanaryVerdict>([new(CanaryVerdictKind.Pass, 7, 0, 0)]);
    var (worker, _, _, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.ReleaseSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.ReleaseCalls.Count).IsEqualTo(1)
      .Because("a restart mid-campaign resumes the campaign, it does not orphan it");
  }

  /// <summary>
  /// Covers lines 200-203 (generic Exception arm): a failure inside the startup held-cohort
  /// campaign must degrade to a logged error and let the ordinary scan loop still run —
  /// otherwise one bad startup call (e.g. the grandfather purge) would silently stop the worker
  /// from ever scanning for new dead letters.
  /// </summary>
  [Test]
  public async Task Canary_StartupCampaignThrows_LogsAndStillRunsTheScanLoopAsync() {
    var svc = new CampaignFake { PurgeShouldThrow = true, Cohorts = [new("fp-aaa", 100, 1)] };
    var (worker, _, logs, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(svc.BeginCalls.Count).IsEqualTo(0)
      .Because("the purge failure aborted the campaign before any cohort was probed");
    var loggedFailure = logs.GetSnapshot().Any(r => r.Level == LogLevel.Warning
      && r.Message.Contains("scan cycle failed", StringComparison.OrdinalIgnoreCase));
    await Assert.That(loggedFailure).IsTrue()
      .Because("a startup campaign failure must be said, not silently swallowed");
  }

  /// <summary>
  /// Covers lines 199-200 (OperationCanceledException arm): the worker shuts down while the
  /// startup held-cohort campaign is still purging. A shutdown mid-campaign is an ordinary
  /// lifecycle event, not a failure — it must exit through the cancellation catch quietly,
  /// never fall through to the generic-Exception arm that logs a scan-cycle failure.
  /// </summary>
  /// <remarks>
  /// The worker must be SUSPENDED on the campaign when the shutdown arrives, so the cancellation resumes it
  /// there. This test used to start the worker on a pool thread and cancel on the purge's entry signal from
  /// the test thread; that signal is raised before the purge starts waiting, so the cancellation could land
  /// first, and then the purge, the campaign and the worker's await on it all completed synchronously. The
  /// test passed either way, but the resume after the campaign await (a compiler branch the coverage tools
  /// report on the <c>if (campaignMode != Off)</c> line) ran only when the race went one way, and the
  /// library-wide coverage gate failed when it did not. Driving ExecuteAsync on this thread removes the
  /// race: the call returns only at the body's first suspension, which here is the campaign's purge.
  /// </remarks>
  [Test]
  public async Task Canary_CanceledDuringStartupCampaign_ExitsWithoutLoggingAnErrorAsync() {
    var svc = new CampaignFake { BlockPurgeUntilCanceled = true, Cohorts = [new("fp-aaa", 100, 1)] };
    var (worker, _, logs, _) = _build(_opts(RetryHeldOnStartupMode.Canary), svc);
    using var cts = new CancellationTokenSource();

    var run = worker.ExecuteDirectlyAsync(cts.Token);

    await Assert.That(svc.PurgeStartedSignal.Task.IsCompleted).IsTrue()
      .Because("precondition: the body ran on this thread as far as the campaign's purge");
    await Assert.That(run.IsCompleted).IsFalse()
      .Because("precondition: the body is suspended awaiting the campaign, so the shutdown resumes it there");

    await cts.CancelAsync();
    await run.WaitAsync(_timeout);

    await Assert.That(run.IsCompletedSuccessfully).IsTrue()
      .Because("the cancellation arm returns from the worker; it neither faults nor rethrows");

    await Assert.That(svc.CallOrder.Contains("list")).IsFalse()
      .Because("the cancellation happened mid-purge, before the cohort list was ever fetched — "
             + "the campaign never resumed after the shutdown signal");
    var loggedFailure = logs.GetSnapshot().Any(r => r.Level == LogLevel.Warning
      && r.Message.Contains("scan cycle failed", StringComparison.OrdinalIgnoreCase));
    await Assert.That(loggedFailure).IsFalse()
      .Because("a shutdown mid-campaign is ordinary lifecycle, not a failure — it must take the "
             + "cancellation arm quietly, never the generic-Exception arm that logs a scan-cycle "
             + "failure");
  }

  /// <summary>
  /// Covers lines 479, 482-484: the if (pruned > 0) body — LogStackHistoryPruned plus the
  /// stack-history metrics. Retention that deletes rows without reporting how many is
  /// indistinguishable from retention that silently does nothing.
  /// </summary>
  [Test]
  public async Task Scan_PrunesStackHistory_ReportsTheActualPrunedCountAsync() {
    var svc = new CampaignFake { PruneReturnValue = 42 };
    var opts = _opts(RetryHeldOnStartupMode.Off);
    opts.StackHistoryRetentionDays = 90;
    var (worker, _, logs, _) = _build(opts, svc);
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await svc.FetchSignal(1).WaitAsync(_timeout);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var logged = logs.GetSnapshot().Any(r => r.Level == LogLevel.Information
      && r.Message.Contains("42", StringComparison.Ordinal)
      && r.Message.Contains("90", StringComparison.Ordinal));
    await Assert.That(logged).IsTrue()
      .Because("an operator watching the log must see how many rows the rolling window actually "
             + "removed, not just that a prune ran — a report of 0 pruned looks identical to "
             + "retention silently doing nothing");
  }
}
