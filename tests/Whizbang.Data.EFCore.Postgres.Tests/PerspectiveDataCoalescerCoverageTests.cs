// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Coverage for <see cref="PerspectiveDataCoalescer.HasCoalescer"/> and the idempotency guard in
/// <see cref="PerspectiveDataCoalescer.EnsureHooked"/>. No Postgres container needed — both target
/// paths are pure in-process bookkeeping (a <c>ConcurrentDictionary</c> lookup and a
/// <c>ConditionalWeakTable</c> guard); the second test tracks an entity through EF Core's InMemory
/// provider purely to observe how many times <c>ChangeTracker.Tracked</c> actually fired.
/// <para>
/// <c>_coalescers</c> is process-global — the same shared-static hazard already recorded for
/// <c>SplitModeChangeTrackerHydrator</c> in <c>SplitModeChangeTrackerHydratorCoverageTests</c> and for
/// <c>IntegrityManifestReceptors._pagesFollowed</c> in <c>scratchpad/residue.md</c>. It runs alone
/// (<see cref="NotInParallelAttribute"/> with no key), as <c>OrderSchemaEvolutionComplexTypeTests</c> does while
/// it registers and clears this exact registry against a real container, so this file's <c>Register</c>/<c>Clear</c>
/// calls can never interleave with that suite's.
/// </para>
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveDataCoalescer.cs</code-under-test>
[Category("Shard1")]
[NotInParallel] // Resets a process-wide registry the database tests read (#1903): runs alone, after the parallel tests.
public class PerspectiveDataCoalescerCoverageTests {

  private sealed class RegisteredProbeModel;
  private sealed class NeverRegisteredProbeModel;
  private sealed class HookProbeEntity {
    public Guid Id { get; set; }
  }

  private sealed class HookProbeDbContext(DbContextOptions<HookProbeDbContext> options) : DbContext(options) {
    // The probe entity joins the model here: a DbSet would exist only to be discovered, which the
    // analyzers read as an unused member.
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<HookProbeEntity>();
      base.OnModelCreating(modelBuilder);
    }
  }

  [After(Test)]
  public void ClearAfter() => PerspectiveDataCoalescer.Clear();  // global registry — reset so tests stay independent

  // HasCoalescer is the query surface a caller (or future generated registration code, mirroring
  // SplitModeChangeTrackerHydrator.HasHydrator's role for scoped-access tracking decisions) uses to
  // ask "would Coalesce actually do anything for this model type?" without paying for a Coalesce
  // call. If it always answered false, a caller gating on it would believe no model ever needs
  // coalescing and skip work that was actually necessary — or if it always answered true, would do
  // unnecessary tracked-context bookkeeping for models with no null-collection risk at all.
  [Test]
  public async Task HasCoalescer_RegisteredType_ReturnsTrueAsync() {
    var probeType = typeof(RegisteredProbeModel);
    PerspectiveDataCoalescer.Register(probeType, static _ => { });

    await Assert.That(PerspectiveDataCoalescer.HasCoalescer(probeType)).IsTrue()
      .Because("a type that was just registered must be reported as having a coalescer");
  }

  [Test]
  public async Task HasCoalescer_UnregisteredType_ReturnsFalseAsync() {
    await Assert.That(PerspectiveDataCoalescer.HasCoalescer(typeof(NeverRegisteredProbeModel))).IsFalse()
      .Because("a type nothing ever registered must not be reported as coalesced — a false positive here "
             + "would make a caller skip a real null-coalescing pass it still needs");
  }

  // EnsureHooked's guard is what keeps the ChangeTracker.Tracked subscription to exactly one per
  // DbContext instance. If a repeated EnsureHooked call (every single-row read seam calls it) ever
  // re-subscribed instead of returning early, every tracked entity's coalescer would run once per
  // extra subscription — for a coalescer that mutates a collection in place (turning null into []),
  // running it N times is harmless, but the doubled ChangeTracker.Tracked delegate chain would still
  // silently multiply the cost of every future tracked read for the life of the context, and a
  // future coalescer that is NOT idempotent to re-invocation would corrupt data on the second pass.
  [Test]
  public async Task EnsureHooked_CalledTwiceOnSameContext_SubscribesOnlyOnceAsync() {
    var probeType = typeof(HookProbeEntity);
    var invocationCount = 0;
    PerspectiveDataCoalescer.Register(probeType, _ => invocationCount++);

    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<HookProbeDbContext>()
      .UseInMemoryDatabase($"coalescer-hook-{Guid.NewGuid()}")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    await using var context = new HookProbeDbContext(options);

    PerspectiveDataCoalescer.EnsureHooked(context);
    PerspectiveDataCoalescer.EnsureHooked(context);  // second call must be a no-op

    context.Add(new HookProbeEntity { Id = Guid.NewGuid() });

    await Assert.That(invocationCount).IsEqualTo(1)
      .Because("a second EnsureHooked call on the same context must not add a second Tracked subscription — "
             + "one tracked entity must fire the coalescer exactly once, not once per redundant EnsureHooked call");
  }
}
