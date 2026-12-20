// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// The maintenance step that prunes the saga claims nothing will read again, and keeps the one that is
/// a record.
/// </summary>
/// <remarks>
/// <para>
/// A saga takes claims as it runs: one per stranded-saga sweep tick, one for its completion and one per
/// continuation it asks for. Nothing removed them, although the docs said something did, so the claim
/// table grew by several rows per saga forever.
/// </para>
/// <para>
/// A sweep claim is dead once its interval has passed, and a completion or continuation claim is taken
/// only when the saga has completed, so each is pruned once older than
/// <see cref="SagaOptions.ClaimRetention"/>. The abandonment claim is kept: it is the record that stops
/// the sweep re-arming an abandoned saga (#971), and it goes only when an operator re-drives the saga.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaClaimPruneStep.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaClaimPruneStepTests {
  private static readonly DateTimeOffset _now = DateTimeOffset.Parse("2026-09-30T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  private static ServiceProvider _services(IClaimedEmissionStore? store, DutyHolderWorker? holder = null, SagaOptions? options = null) {
    var services = new ServiceCollection();
    services.AddSingleton(options ?? new SagaOptions { TimeProvider = new FixedClock(_now) });
    if (store is not null) {
      services.AddSingleton(store);
    }
    if (holder is not null) {
      services.AddSingleton(holder);
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Run_PrunesSweepCompletionAndContinuationClaimsPastTheRetention_AndKeepsAbandonmentsAsync() {
    var store = new RecordingStore();
    await using var services = _services(store);

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(services, CancellationToken.None);

    await Assert.That(store.Pruned.Select(p => p.Prefix)).IsEquivalentTo(["saga-watchdog-sweep:", "saga-completed:", "saga-continuation:", "saga-outcome:", "saga-deadline:"]);
    await Assert.That(store.Pruned.All(p => p.Before == _now - new SagaOptions().ClaimRetention)).IsTrue()
      .Because("a claim is pruned only once it is older than the retention window");
    await Assert.That(store.Pruned.Any(p => SagaStallGuard.ClaimKey("AnySaga", Guid.Empty).StartsWith(p.Prefix, StringComparison.Ordinal))).IsFalse()
      .Because("the abandonment claim is what keeps an abandoned saga from being re-armed; pruning it would undo #971");
  }

  [Test]
  public async Task Run_UsesTheConfiguredRetentionAsync() {
    var store = new RecordingStore { Deletes = 0 };
    await using var services = _services(store, options: new SagaOptions { TimeProvider = new FixedClock(_now), ClaimRetention = TimeSpan.FromDays(2) });

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(services, CancellationToken.None);

    await Assert.That(store.Pruned.Select(p => p.Before).Distinct()).IsEquivalentTo([_now.AddDays(-2)]);
  }

  /// <summary>
  /// With no <see cref="SagaOptions"/> and no clock registered the step still prunes every spent prefix,
  /// on one cutoff taken from the system clock, rather than skipping the cycle. The cutoff's value is
  /// pinned by <see cref="Run_NoOptionsRegistered_MeasuresTheDefaultRetentionFromTheHostClockAsync"/>,
  /// which supplies the clock; this test reads no clock itself.
  /// </summary>
  [Test]
  public async Task Run_NoOptionsRegistered_PrunesOnTheDefaultRetentionFromTheSystemClockAsync() {
    var store = new RecordingStore();
    var services = new ServiceCollection();
    services.AddSingleton<IClaimedEmissionStore>(store);
    await using var provider = services.BuildServiceProvider();

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(provider, CancellationToken.None);

    await Assert.That(store.Pruned.Select(p => p.Prefix)).IsEquivalentTo(SagaClaimPruneStep.SpentClaimPrefixes);
    await Assert.That(store.Pruned.Select(p => p.Before).Distinct().Count()).IsEqualTo(1)
      .Because("one cycle prunes every spent prefix on the same cutoff");
  }

  /// <summary>
  /// With no <see cref="SagaOptions"/> registered the cutoff is the default retention before the host's
  /// clock, the <see cref="TimeProvider"/> in the container, as every other worker reads it.
  /// </summary>
  [Test]
  public async Task Run_NoOptionsRegistered_MeasuresTheDefaultRetentionFromTheHostClockAsync() {
    var store = new RecordingStore();
    var services = new ServiceCollection();
    services.AddSingleton<IClaimedEmissionStore>(store);
    services.AddSingleton<TimeProvider>(new FixedClock(_now));
    await using var provider = services.BuildServiceProvider();

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(provider, CancellationToken.None);

    var expected = _now - new SagaOptions().ClaimRetention;
    await Assert.That(store.Pruned.Select(p => p.Prefix)).IsEquivalentTo(SagaClaimPruneStep.SpentClaimPrefixes);
    await Assert.That(store.Pruned.All(p => p.Before == expected)).IsTrue()
      .Because("the cutoff is the default retention before the registered clock's now");
  }

  /// <summary>With no claim store there is nothing to prune, and the step does not fail the cycle.</summary>
  [Test]
  public async Task Run_NoClaimStore_DoesNothingAsync() {
    await using var services = _services(store: null);

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(services, CancellationToken.None);

    await Assert.That(new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).Name).IsEqualTo("saga-claim-prune");
  }

  /// <summary>
  /// With role assignment managing the maintainer duty, only its holder prunes, so the fleet issues one
  /// delete per cycle rather than one per instance.
  /// </summary>
  /// <param name="holds">Whether this instance holds the maintainer duty.</param>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Run_WithTheMaintainerDutyAssigned_PrunesOnlyOnItsHolderAsync(bool holds) {
    var store = new RecordingStore();
    var holder = _holder(grants: holds);
    await holder.RunOnceAsync(CancellationToken.None);
    await using var services = _services(store, holder);

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(services, CancellationToken.None);

    await Assert.That(holder.Holds(StartupDuties.MAINTAINER)).IsEqualTo(holds)
      .Because("the precondition: the holder loop won or lost the duty as arranged");
    await Assert.That(store.Pruned.Count > 0).IsEqualTo(holds);
  }

  /// <summary>
  /// A holder loop that does not manage the maintainer duty says nothing about it, so every instance
  /// prunes, as without role assignment. The delete is by age and idempotent, so running it on each
  /// instance costs a repeated no-op, not a wrong answer.
  /// </summary>
  [Test]
  public async Task Run_HolderLoopWithoutTheMaintainerDuty_PrunesOnEveryInstanceAsync() {
    var store = new RecordingStore();
    var holder = _holder(grants: false, role: StartupDuties.MIGRATOR);
    await using var services = _services(store, holder);

    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(services, CancellationToken.None);

    await Assert.That(store.Pruned).IsNotEmpty();
  }

  /// <summary>The prefixes the step prunes are the ones the guards build their keys with.</summary>
  [Test]
  public async Task SpentClaimPrefixes_MatchTheGuardsKeyConventionsAsync() {
    var sagaId = Guid.CreateVersion7();

    await Assert.That(SagaCompletionGuard.ClaimKey("S", sagaId)).StartsWith("saga-completed:");
    await Assert.That(SagaContinuationGuard.ClaimKey("S", sagaId, "Next")).StartsWith("saga-continuation:");
    await Assert.That(SagaStallGuard.ClaimKey("S", sagaId)).StartsWith("saga-abandoned:");
    await Assert.That(SagaDeadlineGuard.ClaimKey("S", sagaId)).StartsWith("saga-deadline:");
    await Assert.That(() => SagaDeadlineGuard.ClaimKey(" ", sagaId)).ThrowsExactly<ArgumentException>();
  }

  /// <summary>
  /// The general expiry prune leaves every saga claim to this step: a completion claim lives out the
  /// saga retention instead of going a day after its expiry, and an abandonment claim never goes (#999).
  /// </summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task AddWhizbangSagas_RetainsEverySagaPrefixFromTheGeneralPrune_OnceEachAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddWhizbangSagas();

    var retained = services
      .Where(d => d.ServiceType == typeof(RetainedClaimKeyPrefix))
      .Select(d => ((RetainedClaimKeyPrefix)d.ImplementationInstance!).KeyPrefix)
      .ToList();
    await Assert.That(retained).IsEquivalentTo(["saga-watchdog-sweep:", "saga-completed:", "saga-continuation:", "saga-outcome:", "saga-deadline:", "saga-abandoned:", "saga-closed:", "saga-reclaim:"]);
    await Assert.That(SagaStallGuard.ClaimKey("S", Guid.Empty)).StartsWith(SagaClaimPruneStep.STALLED_CLAIM_PREFIX);
    await Assert.That(SagaReclaimGuard.ClaimKey("S", Guid.Empty)).StartsWith(SagaClaimPruneStep.RECLAIM_CLAIM_PREFIX);
  }

  /// <summary>
  /// The outcome claim is owned by the saga framework like the completion claim: it is kept out of the
  /// general expiry prune and pruned by this step on <see cref="SagaOptions.ClaimRetention"/> (#2688).
  /// </summary>
  [Test]
  public async Task OwnedClaimPrefixes_IncludeTheOutcomePrefixAsync() {
    var outcomeKey = SagaOutcomeGuard.ClaimKey("S", Guid.CreateVersion7());

    await Assert.That(SagaClaimPruneStep.GetOwnedClaimPrefixes().Any(p => outcomeKey.StartsWith(p, StringComparison.Ordinal))).IsTrue()
      .Because("a prefix the saga framework does not own is pruned by the general prune a day after its 30-minute expiry");
    await Assert.That(SagaClaimPruneStep.SpentClaimPrefixes).Contains("saga-outcome:")
      .Because("the outcome claim is taken only when the run ended, so it is spent on the same retention as the completion claim");
  }

  /// <summary>
  /// An outcome claim survives the general expiry prune, which used to delete it about a day after it was
  /// taken and let a re-driven, rolled-back run publish a commit (#2688), and goes only once it is older
  /// than <see cref="SagaOptions.ClaimRetention"/>. Both prunes run as the host registers them.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-outcome-claims-retained</docs>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task OutcomeClaims_AreRetainedPastTheGeneralPrune_AndPrunedAfterClaimRetentionAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var clock = new ManualClock(_now);
    var claims = new ClaimTable(clock);
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddSingleton<IClaimedEmissionStore>(claims);
    services.AddSingleton<TimeProvider>(clock);
    await using var provider = services.BuildServiceProvider();
    provider.GetRequiredService<SagaOptions>().TimeProvider = clock;
    var outcomeKey = SagaOutcomeGuard.ClaimKey("S", Guid.CreateVersion7());
    await claims.TryClaimAsync(outcomeKey, Guid.CreateVersion7(), CancellationToken.None);
    var generalPrune = new ClaimedEmissionPruneStep(NullLogger<ClaimedEmissionPruneStep>.Instance, clock);
    var sagaPrune = new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance);

    clock.Advance(ClaimTable.Expiry + ClaimedEmissionPruneStep.Grace + TimeSpan.FromHours(1));
    await generalPrune.RunAsync(provider, CancellationToken.None);
    await sagaPrune.RunAsync(provider, CancellationToken.None);
    await Assert.That(claims.IsHeld(outcomeKey)).IsTrue()
      .Because("past its expiry and the general prune's grace, the outcome claim is still what refuses a second outcome");

    clock.Advance(new SagaOptions().ClaimRetention);
    await sagaPrune.RunAsync(provider, CancellationToken.None);
    await Assert.That(claims.IsHeld(outcomeKey)).IsFalse()
      .Because("once older than the claim retention it is spent and the saga prune removes it");
  }

  /// <summary>
  /// The closed claim is the run's durable closed marker, what recovery reads first and what cleanup is
  /// gated on (#2690): neither prune ever removes it, however old it is.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-closed-marker-is-a-claim</docs>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task ClosedClaims_AreNeverPrunedAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var clock = new ManualClock(_now);
    var claims = new ClaimTable(clock);
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddSingleton<IClaimedEmissionStore>(claims);
    await using var provider = services.BuildServiceProvider();
    provider.GetRequiredService<SagaOptions>().TimeProvider = clock;
    var closedKey = SagaClosedGuard.ClaimKey("S", Guid.CreateVersion7());
    await claims.TryClaimAsync(closedKey, Guid.CreateVersion7(), CancellationToken.None);

    clock.Advance(TimeSpan.FromDays(3650));
    await new ClaimedEmissionPruneStep(NullLogger<ClaimedEmissionPruneStep>.Instance, clock).RunAsync(provider, CancellationToken.None);
    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(provider, CancellationToken.None);

    await Assert.That(claims.IsHeld(closedKey)).IsTrue();
    await Assert.That(SagaClaimPruneStep.SpentClaimPrefixes.Any(p => closedKey.StartsWith(p, StringComparison.Ordinal))).IsFalse();
  }

  /// <summary>
  /// A run's reclaim claim is kept for good, like its closed claim, by both the saga prune and the general expiry prune:
  /// a closed run the stranded-saga sweep keeps seeing would otherwise be given its reclaim again each time it was
  /// pruned (#2744).
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-reclaim-claim-kept-for-good</docs>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task ReclaimClaims_AreNeverPrunedAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var clock = new ManualClock(_now);
    var claims = new ClaimTable(clock);
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddSingleton<IClaimedEmissionStore>(claims);
    await using var provider = services.BuildServiceProvider();
    provider.GetRequiredService<SagaOptions>().TimeProvider = clock;
    var reclaimKey = SagaReclaimGuard.ClaimKey("S", Guid.CreateVersion7());
    await claims.TryClaimAsync(reclaimKey, Guid.CreateVersion7(), CancellationToken.None);

    clock.Advance(TimeSpan.FromDays(3650));
    await new ClaimedEmissionPruneStep(NullLogger<ClaimedEmissionPruneStep>.Instance, clock).RunAsync(provider, CancellationToken.None);
    await new SagaClaimPruneStep(NullLogger<SagaClaimPruneStep>.Instance).RunAsync(provider, CancellationToken.None);

    await Assert.That(claims.IsHeld(reclaimKey)).IsTrue();
    await Assert.That(SagaClaimPruneStep.SpentClaimPrefixes.Any(p => reclaimKey.StartsWith(p, StringComparison.Ordinal))).IsFalse();
    await Assert.That(() => SagaReclaimGuard.ClaimKey(" ", Guid.Empty)).ThrowsExactly<ArgumentException>();
  }

  [Test]
  public async Task Options_ClaimRetention_MustBePositiveAsync() {
    await Assert.That(() => new SagaOptions { ClaimRetention = TimeSpan.Zero }).ThrowsExactly<ArgumentOutOfRangeException>();
  }

  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task AddWhizbangSagas_RegistersTheStepOnce_HoweverOftenItIsCalledAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddWhizbangSagas();

    await Assert.That(services.Count(d => d.ServiceType == typeof(IMaintenanceStep)
                                       && d.ImplementationType == typeof(SagaClaimPruneStep))).IsEqualTo(1);
  }

  private static DutyHolderWorker _holder(bool grants, string role = StartupDuties.MAINTAINER) =>
    new(new Elector(grants), new NoOwedWork(), [new Handler(role)], [],
      Options.Create(new RoleAssignmentOptions { Roles = { StartupDuties.MIGRATOR } }),
      NullLogger<DutyHolderWorker>.Instance, signalBus: null);

  private sealed record PruneCall(string Prefix, DateTimeOffset Before);

  private sealed class RecordingStore : IClaimedEmissionStore {
    public List<PruneCall> Pruned { get; } = [];
    /// <summary>How many claims each prune reports deleting.</summary>
    public int Deletes { get; init; } = 1;
    public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<int> PruneAsync(string keyPrefix, DateTimeOffset claimedBefore, CancellationToken cancellationToken) {
      Pruned.Add(new PruneCall(keyPrefix, claimedBefore));
      return Task.FromResult(Deletes);
    }
  }

  private sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public override DateTimeOffset GetUtcNow() => now;
  }

  private sealed class Grant : IDutyGrant {
    public string Duty => StartupDuties.MAINTAINER;
    public DateTimeOffset AcquiredAt => DateTimeOffset.UnixEpoch;
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class Elector(bool grants) : IDutyElector {
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      Task.FromResult(grants ? DutyAttempt.Granted(new Grant()) : DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere"));
  }

  private sealed class NoOwedWork : IPendingDutyWorkStore {
    public Task OweAsync(string role, string workKey, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<PendingDutyWork>> ListOwedAsync(string role, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<PendingDutyWork>>([]);
    public Task<DutyWorkCompletion> CompleteAsync(PendingDutyWork work, IDutyGrant grant, CancellationToken cancellationToken) =>
      Task.FromResult(DutyWorkCompletion.Completed);
    public Task<bool> RecordFailureAsync(PendingDutyWork work, IDutyGrant grant, string failure, CancellationToken cancellationToken) =>
      Task.FromResult(true);
  }

  private sealed class Handler(string role) : IDutyWorkHandler {
    public string Role => role;
    public string WorkKey => "SagaClaimPruneTest";
    public ValueTask<DutyWorkResult> RunAsync(IDutyGrant grant, CancellationToken cancellationToken) =>
      ValueTask.FromResult(DutyWorkResult.Done());
  }
}
