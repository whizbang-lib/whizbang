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
/// #3051: a seal stopped at an event that cannot be repaired no longer hides every gap beyond one audit's reach above it.
/// A window that verifies on its own above the seal is kept beside it (the seal takes it once it reaches it), and a walk
/// past a window that did not seal goes on from where the last audit's walk stopped, past every kept range, so the rest of
/// the history above the seal is compared within a bounded number of audits. The seal keeps its meaning: every position
/// below it verified against the origin's current generation.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1280_AnAuditWalksPastAWindowItCannotSeal.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
[Category("Integration")]
[Category("Shard4")]
public class AuditWalkPastStuckSealSqlTests : EFCoreTestBase {
  private const long GENERATION = 5;
  private const long SEAL = 130;

  [Test]
  public async Task AWindowVerifiedAboveTheSeal_IsKept_AndTheSealTakesItOnceItReachesItAsync() {
    var (coordinator, origin) = await _sealedAsync();

    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 140, 150);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(SEAL)
      .Because("the seal claims every position below it verified; [130, 140) was not");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("140-150");

    await coordinator.AdvanceIntegritySealAsync(origin, 140);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(150L)
      .Because("once [130, 140) verifies, the window kept above it joins the seal");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("");
  }

  [Test]
  public async Task WindowsKeptSideBySide_MergeIntoOneRangeAsync() {
    var (coordinator, origin) = await _sealedAsync();

    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 160, 170);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 140, 150);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 150, 160);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 190, 200);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 165, 175);

    await Assert.That(await _keptAsync(origin)).IsEqualTo("140-175,190-200")
      .Because("a range that touches or overlaps a kept one joins it; one apart from every kept range stays apart");
  }

  [Test]
  public async Task AWindowVerifiedAgainstAnotherGeneration_IsNotKeptAsync() {
    var (coordinator, origin) = await _sealedAsync();

    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION + 1, 140, 150);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION - 1, 140, 150);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION + 1, 100, 150);

    await Assert.That(await _keptAsync(origin)).IsEqualTo("")
      .Because("a window verified against a generation other than the recorded one says nothing about the history now");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(SEAL);
  }

  [Test]
  [Arguments(130L)]
  [Arguments(120L)]
  public async Task AWindowFromTheSeal_AdvancesItAsync(long from) {
    var (coordinator, origin) = await _sealedAsync();
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 150, 160);

    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, from, 150);

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(160L)
      .Because("a window at or below the seal extends it, and the seal then takes the range kept where the window ends");
    await Assert.That(await _keptAsync(origin)).IsEqualTo("");
  }

  [Test]
  public async Task AnEmptyWindow_OrAnOriginWithNoSeal_KeepsNothingAsync() {
    var (coordinator, origin) = await _sealedAsync();
    var unknown = TrackedGuid.New().Value;

    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 150, 150);
    await coordinator.IntegrityKeepVerifiedRangeAsync(unknown, GENERATION, 150, 160);

    await Assert.That(await _keptAsync(origin)).IsEqualTo("");
    await Assert.That(await _keptAsync(unknown)).IsEqualTo("")
      .Because("an origin with no seal row recorded no generation to verify against");
    await Assert.That(await coordinator.GetIntegritySealAsync(unknown)).IsEqualTo(0L);
  }

  [Test]
  public async Task PastSixtyFourRanges_TheHighestGoAsync() {
    var (coordinator, origin) = await _sealedAsync();

    for (var n = 65; n >= 1; n--) {
      await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, SEAL + (10 * n), SEAL + (10 * n) + 5);
    }

    var kept = (await _keptAsync(origin)).Split(',');
    await Assert.That(kept.Length).IsEqualTo(64);
    await Assert.That(kept[^1]).IsEqualTo("770-775")
      .Because("the highest go, which re-asks them and never trusts more");
  }

  [Test]
  public async Task AWalkPastAWindowThatDidNotSeal_GoesOnFromTheLastWalksCursor_PastEveryKeptRangeAsync() {
    var (coordinator, origin) = await _sealedAsync();
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 140, 180);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 200, 210);
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 210, 230);

    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 140)).IsEqualTo(180L)
      .Because("the window at the seal did not seal, and the history kept above it is not asked for again");
    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 185)).IsEqualTo(185L);

    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 200);

    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 140)).IsEqualTo(230L)
      .Because("the last audit's walk stopped at 200: this one spends its budget from there, past the ranges kept there");
    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 240)).IsEqualTo(240L)
      .Because("a walk already past the cursor goes on from where it is");
  }

  [Test]
  public async Task AWalkWhoseWindowSealed_GoesOnFromTheSeal_NotTheCursorAsync() {
    var (coordinator, origin) = await _sealedAsync();
    await coordinator.IntegrityKeepVerifiedRangeAsync(origin, GENERATION, 150, 160);
    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 300);
    await coordinator.AdvanceIntegritySealAsync(origin, 140);

    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 140)).IsEqualTo(140L)
      .Because("a walk whose window sealed catches the seal up window by window; jumping would cost it the rest of its budget");
    await coordinator.AdvanceIntegritySealAsync(origin, 150);
    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 150)).IsEqualTo(160L)
      .Because("the seal took the range kept where the window ended");
  }

  [Test]
  public async Task ACursorTakenUnderAnotherGeneration_IsNotFollowedAsync() {
    var (coordinator, origin) = await _sealedAsync();
    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 300);

    _ = await coordinator.EnsureIntegritySealGenerationAsync(origin, GENERATION + 1,
      new IntegrityHistoryRewrite(GENERATION, 500) { Ranges = [new IntegrityRewriteRange(null, 500, 510)] });

    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 140)).IsEqualTo(140L)
      .Because("a rewrite since the cursor was taken may have reached the history the cursor would skip");
  }

  [Test]
  public async Task AWalkThatReachedTheHead_ClearsTheCursorAsync() {
    var (coordinator, origin) = await _sealedAsync();
    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 300);

    await coordinator.IntegrityRecordWalkStoppedAsync(origin, null);

    await Assert.That(await coordinator.IntegrityWalkFromAsync(origin, 140)).IsEqualTo(140L)
      .Because("the walk reached the head, so the next one starts over above the seal");
    await Assert.That(await _cursorAsync(origin)).IsEqualTo("");
  }

  [Test]
  public async Task ACursorAtOrBelowTheSeal_IsNotKept_AndAnUnchangedOneIsNotRewrittenAsync() {
    var (coordinator, origin) = await _sealedAsync();

    await coordinator.IntegrityRecordWalkStoppedAsync(origin, SEAL);
    await Assert.That(await _cursorAsync(origin)).IsEqualTo("")
      .Because("a walk that stopped at the seal has nothing further up to resume");

    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 300);
    var written = await _rowVersionAsync(origin);
    await coordinator.IntegrityRecordWalkStoppedAsync(origin, 300);
    await coordinator.IntegrityRecordWalkStoppedAsync(TrackedGuid.New().Value, 300);

    await Assert.That(await _cursorAsync(origin)).IsEqualTo($"300@{GENERATION}");
    await Assert.That(await _rowVersionAsync(origin)).IsEqualTo(written)
      .Because("the seal row is written only when the cursor changes");
  }

  [Test]
  public async Task AnOriginWithNoSeal_IsWalkedFromWhereTheWindowEndedAsync() {
    IWorkCoordinator coordinator = _coordinator(CreateDbContext());

    await Assert.That(await coordinator.IntegrityWalkFromAsync(TrackedGuid.New().Value, 40)).IsEqualTo(40L);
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

  /// <summary>A consumer of a new origin, at generation 5, sealed through 130 and stopped there; read through the interface
  /// every engine implements.</summary>
  private async Task<(IWorkCoordinator Coordinator, Guid Origin)> _sealedAsync() {
    var coordinator = _coordinator(CreateDbContext());
    var origin = TrackedGuid.New().Value;
    await coordinator.EnsureIntegritySealGenerationAsync(origin, GENERATION);
    await coordinator.AdvanceIntegritySealAsync(origin, SEAL);
    return (coordinator, origin);
  }

  /// <summary>The kept ranges, as from-until pairs.</summary>
  private Task<string> _keptAsync(Guid origin) => _scalarAsync(origin, """
    SELECT COALESCE(string_agg(r.f || '-' || r.u, ',' ORDER BY r.f), '')
    FROM wh_integrity_seals s
    LEFT JOIN LATERAL unnest(s.verified_above_from, s.verified_above_until) AS r(f, u) ON true
    WHERE s.origin_service_id = $1
    """);

  /// <summary>The walk cursor, as position@generation, empty when there is none.</summary>
  private Task<string> _cursorAsync(Guid origin) => _scalarAsync(origin, """
    SELECT COALESCE(s.walk_resume_from || '@' || s.walk_resume_generation, '')
    FROM wh_integrity_seals s WHERE s.origin_service_id = $1
    """);

  /// <summary>The seal row's tuple version, which changes on every write.</summary>
  private Task<string> _rowVersionAsync(Guid origin) => _scalarAsync(origin,
    "SELECT s.xmin::text FROM wh_integrity_seals s WHERE s.origin_service_id = $1");

  private async Task<string> _scalarAsync(Guid origin, string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    return (string?)await cmd.ExecuteScalarAsync() ?? "";
  }
}
