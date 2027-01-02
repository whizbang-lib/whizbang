// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DeadLetters;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The default members of <see cref="IDeadLetterRecoveryService"/>, through a service that implements only what it must: a
/// store that can't tell which messages wait for a version reports none, and releases none.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/IDeadLetterRecoveryService.cs</code-under-test>
public class DeadLetterRecoveryServiceDefaultInterfaceTests {
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "A default interface member is reached only through the interface, which is what is tested")]
  private readonly IDeadLetterRecoveryService _service = new MinimalRecoveryService();

  /// <summary>#3375: null is "none waits", which the health source reports as operational.</summary>
  [Test]
  public async Task GetWaitingForAVersionAsync_DefaultImplementation_ReportsNoneAsync() {
    var waiting = _service.GetWaitingForAVersionAsync();

    await Assert.That(waiting.IsCompletedSuccessfully).IsTrue().Because("the default asks no store");
    await Assert.That(await waiting).IsNull();
  }

  [Test]
  public async Task ReleaseReadableAsync_DefaultImplementation_ReleasesNoneAsync() =>
    await Assert.That(await _service.ReleaseReadableAsync("build-2", [new MessageContract("Shop.Orders.OrderPlaced", 2)], staggerMinutes: 0)).IsEqualTo(0);

  // Implements only the members without a default, so every default body is the interface's own.
  private sealed class MinimalRecoveryService : IDeadLetterRecoveryService {
    public Task<IReadOnlyList<DeadLetterEntry>> FetchDueAsync(int maxCount, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> RecoverAsync(Guid deadLetterId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task MarkHoldingAsync(Guid deadLetterId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task MarkPermanentlyFailedAsync(Guid deadLetterId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task MarkDiscardedAsync(Guid deadLetterId, string note, CancellationToken ct = default) => throw new NotSupportedException();
    public Task ScheduleNextAttemptAsync(Guid deadLetterId, DateTimeOffset nextAt, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> ResetForGenerationAsync(string currentGeneration, int staggerMinutes, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> PurgeUndeliverableHeldAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<HeldCohort>> ListHeldCohortsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> BeginCanaryProbesAsync(string fingerprint, string generation, int probeSize, int generationBudget, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<CanaryVerdict> EvaluateCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> ReleaseHeldCohortAsync(string fingerprint, TimeSpan stagger, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> GetPassedCampaignFingerprintsAsync(string generation, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> BeginTrickleWaveAsync(string fingerprint, string generation, int waveSize, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> CountWaveRequarantinesAsync(string fingerprint, string generation, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<UnstackedDeadLetter>> FetchUnstackedAsync(int maxCount, CancellationToken ct = default) => throw new NotSupportedException();
    public Task RecordStackAsync(Guid deadLetterId, StackIdentity stack, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> RecordStacksAsync(IReadOnlyList<(Guid DeadLetterId, StackIdentity Stack)> entries, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<int> PruneStackHistoryAsync(int retentionDays, CancellationToken ct = default) => throw new NotSupportedException();
  }
}
