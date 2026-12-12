// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3024: a consumer's generation guard subtracts the rewritten ranges it counts from what it verified, instead of
/// lowering its seal to the lowest of them and forgetting everything above. The seal keeps its meaning (every position
/// below it verified against the origin's current generation): it falls to the first position a rewrite reached below
/// it. What lies above, verified and not reached, is kept, and the seal takes it back as soon as it reaches it, so a
/// consumer re-verifies what the rewrite reached and nothing else.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1251_ASealKeepsWhatARewriteDidNotReach.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
[Category("Integration")]
[Category("Shard4")]
public class SealKeptRangesSqlTests : EFCoreTestBase {
  private const long HEAD = 130;

  [Test]
  public async Task ARewriteBelowTheSeal_LowersItToTheRangesStart_AndKeepsWhatLiesAboveAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (0, 10))))
      .IsFalse().Because("the round in flight was asked from the old seal");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(0L)
      .Because("the seal claims everything below it verified against the current generation: the rewrite reached 0");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("10-130");

    await coordinator.AdvanceIntegritySealAsync(origin, 10);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(HEAD)
      .Because("once [0, 10) is verified again, everything above it was verified and no rewrite reached it");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("");
  }

  [Test]
  public async Task OverlappingRewrites_LeaveOnlyWhatNeitherReached_VerifiedAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();

    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (20, 40), (30, 50), (80, 90)));
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(20L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("50-80,90-130");
    // A second generation whose ranges overlap the first's.
    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 7, _ranges(6, (45, 60))))
      .IsTrue().Because("nothing below the seal changed, so the round in flight stands");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("60-80,90-130");

    await coordinator.AdvanceIntegritySealAsync(origin, 60);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(80L);
    await coordinator.AdvanceIntegritySealAsync(origin, 90);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(HEAD);
  }

  [Test]
  public async Task ARewriteReachingTheHead_LowersTheSeal_AndKeepsNothingAboveItAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();

    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (100, null)));

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(100L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("").Because("a range with no end known reaches the head");
    await coordinator.AdvanceIntegritySealAsync(origin, 110);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(110L);
  }

  [Test]
  public async Task ARewriteWhileARewriteIsReVerified_TrimsTheKeptRanges_AndProceedsAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();
    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (0, 10)));
    await coordinator.AdvanceIntegritySealAsync(origin, 4);   // part of the way through re-verifying [0, 10)

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 7, _ranges(6, (60, 70))))
      .IsTrue().Because("the seal did not fall: the new rewrite lies above it, inside what was kept");
    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 8, _ranges(7, (6, 8))))
      .IsTrue().Because("a rewrite of what is still being re-verified changes nothing verified");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(4L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("10-60,70-130");

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 9, _ranges(8, (2, 3))))
      .IsFalse().Because("a rewrite below the seal lowers it, wherever the re-verification had reached");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(2L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("3-4,10-60,70-130");

    await coordinator.AdvanceIntegritySealAsync(origin, 10);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(60L);
  }

  [Test]
  public async Task NoRangeCounted_AdoptsTheGeneration_AndKeepsEverythingAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5))).IsTrue();

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(HEAD);
    await Assert.That(await coordinator.GetIntegritySealGenerationAsync(origin)).IsEqualTo(6L);
  }

  [Test]
  public async Task WithoutAUsableAnswer_TheSealResets_AndNothingIsKeptAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();
    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (0, 10)));

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 8, _ranges(7, (50, 60))))
      .IsFalse().Because("ranges counted from a later generation than the recorded one leave rewrites unaccounted for");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(0L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("");
  }

  [Test]
  public async Task TheFloorGuard_OfAnOlderRelease_DropsEveryKeptRangeAboveTheFloorAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();
    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (0, 10)));

    // An answer without ranges, or a consumer instance on an older release: 408's floor.
    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, 7, new IntegrityHistoryRewrite(6, 60)))
      .IsTrue();
    await Assert.That(await _keptAsync(origin)).IsEqualTo("10-60")
      .Because("a floor reaches everything above it: nothing verified above it can be kept");

    await coordinator.AdvanceIntegritySealAsync(origin, 10);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(60L);
  }

  [Test]
  public async Task AnAdvanceShortOfAKeptRange_LeavesItKeptAsync() {
    var (coordinator, origin) = await _sealedAtHeadAsync();
    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, 6, _ranges(5, (0, 10)));

    await coordinator.AdvanceIntegritySealAsync(origin, 5);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(5L);
    await Assert.That(await _keptAsync(origin)).IsEqualTo("10-130");
  }

  [Test]
  public async Task AnAdvance_OfAnOriginWithNoSeal_StartsOneAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var origin = TrackedGuid.New().Value;

    await coordinator.AdvanceIntegritySealAsync(origin, 40);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(40L);
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) {
    _contexts.Add(ctx);
    return new(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  /// <summary>A consumer of a new origin, at generation 5, sealed through the head.</summary>
  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, Guid Origin)> _sealedAtHeadAsync() {
    var coordinator = _coordinator(CreateDbContext());
    var origin = TrackedGuid.New().Value;
    await coordinator.EnsureIntegritySealGenerationAsync(origin, 5);
    await coordinator.AdvanceIntegritySealAsync(origin, HEAD);
    return (coordinator, origin);
  }

  /// <summary>The ranges a consumer counts, of the rewrites since <paramref name="since"/>.</summary>
  private static IntegrityHistoryRewrite _ranges(long since, params (long From, long? Until)[] ranges) =>
    new(since, ranges.Length == 0 ? null : ranges[0].From) {
      Ranges = [.. Array.ConvertAll(ranges, r => new IntegrityRewriteRange(null, r.From, r.Until))],
    };

  /// <summary>The kept ranges, as from-until pairs.</summary>
  private async Task<string> _keptAsync(Guid origin) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(r.f || '-' || r.u, ',' ORDER BY r.f), '')
      FROM wh_integrity_seals s
      LEFT JOIN LATERAL unnest(s.verified_above_from, s.verified_above_until) AS r(f, u) ON true
      WHERE s.origin_service_id = $1
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
