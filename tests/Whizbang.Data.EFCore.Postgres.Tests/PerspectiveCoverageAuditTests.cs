// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3496: the integrity audit's coverage half over a real store. Once the store is verified an audit reads what changed
/// since the last one, still finds every gap at the next audit however it opened, and goes on after a restart.
/// </summary>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveCoverageVerifier.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePerspectiveCoverageVerification.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class PerspectiveCoverageAuditTests : EFCoreTestBase {
  [Test]
  public async Task AnAuditWithNothingNew_ReadsTheSame_HoweverLargeTheStoreIsAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await host.AppendAsync(streams: 200, eventsEach: 5);
    await host.AuditAsync();
    await host.AuditAsync();
    var small = await _quietAuditAsync(host);

    await host.AppendAsync(streams: 8_000, eventsEach: 5);
    await host.AuditAsync();
    await host.AuditAsync();
    var large = await _quietAuditAsync(host);

    Console.WriteLine($"an audit with nothing new touched {small} block(s) at 200 streams and {large} at 8,200");
    await Assert.That(large).IsLessThan(small + 200)
      .Because("the store grew forty-fold and nothing changed since the last audit, so the audit has nothing more to read: "
        + $"{small} block(s) before, {large} after (#3496)");
  }

  [Test]
  public async Task AGapAmongNewEvents_IsFoundByTheNextAuditAsync() {
    await using var host = await _verifiedAsync();

    var gap = await host.AppendAsync(streams: 1, folded: false);

    await Assert.That(await host.AuditAsync()).IsEquivalentTo([(gap[0], AuditedStoreHost.PERSPECTIVE)]);
  }

  [Test]
  public async Task ACursorRemovedFromAVerifiedStream_IsFoundByTheNextAuditAsync() {
    await using var host = await _verifiedAsync();
    var stream = await host.ScalarAsync<Guid>("SELECT stream_id FROM wh_perspective_cursors ORDER BY stream_id OFFSET 10 LIMIT 1");

    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", stream));

    await Assert.That(await host.AuditAsync()).IsEquivalentTo([(stream, AuditedStoreHost.PERSPECTIVE)]);
  }

  [Test]
  public async Task APerspectiveAddedToAVerifiedStore_IsCheckedOverTheWholeHistoryByTheNextAuditAsync() {
    await using var host = await _verifiedAsync();

    await host.AssociateAsync("CoverageAuditAddedPerspective");
    var reported = await host.AuditAsync();

    await Assert.That(reported.Count).IsEqualTo(20).Because("every stream of the history owes the new perspective a row");
    await Assert.That(reported.Select(r => r.Perspective).Distinct()).IsEquivalentTo(["CoverageAuditAddedPerspective"]);
  }

  [Test]
  public async Task WorkThatEndsWithoutARow_IsFoundByTheNextAudit_ThoughItsEventIsBelowTheMarkAsync() {
    await using var host = await _verifiedAsync();
    var stream = (await host.AppendAsync(streams: 1, folded: false))[0];
    await host.ExecuteAsync("""
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      SELECT gen_random_uuid(), es.stream_id, @name, es.event_id, 0, 1, 0, NOW() FROM wh_event_store es WHERE es.stream_id = @id
      """, ("id", stream), ("name", AuditedStoreHost.PERSPECTIVE));
    var whilePending = await host.AuditAsync();

    // The work is given up on, as a dead letter gives it up: the row goes and no cursor was written.
    await host.ExecuteAsync("DELETE FROM wh_perspective_events WHERE stream_id = @id", ("id", stream));
    var afterwards = await host.AuditAsync();

    await Assert.That(whilePending).IsEmpty().Because("the pipeline still has the event");
    await Assert.That(afterwards).IsEquivalentTo([(stream, AuditedStoreHost.PERSPECTIVE)])
      .Because("the pair was passed while its work was pending, so it stayed on the open list (#3496)");
  }

  [Test]
  public async Task AGapNothingRecorded_IsFoundByTheNextFullPassAsync() {
    await using var host = await _verifiedAsync();
    var stream = await host.ScalarAsync<Guid>("SELECT stream_id FROM wh_perspective_cursors ORDER BY stream_id OFFSET 7 LIMIT 1");
    // A delete no trigger sees, as a restored table or a replication tool makes one.
    await host.ExecuteAsync("SET session_replication_role = replica");
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", stream));
    await host.ExecuteAsync("SET session_replication_role = origin");

    var beforeThePass = await host.AuditAsync();
    host.Clock.Advance(TimeSpan.FromHours(24));
    List<(Guid, string)> found = [];
    for (var audit = 0; audit < 26 && found.Count == 0; audit++) {
      found.AddRange(await host.AuditAsync());
    }

    await Assert.That(beforeThePass).IsEmpty().Because("nothing said the cursor was gone");
    await Assert.That(found).IsEquivalentTo([(stream, AuditedStoreHost.PERSPECTIVE)])
      .Because("the full pass reads every stream within its period, whatever changed it (#3496)");
  }

  [Test]
  public async Task AGapNothingRecorded_IsFoundAtOnce_ByAnAuditAskedForOnDemandAsync() {
    await using var host = await _verifiedAsync();
    var stream = await host.ScalarAsync<Guid>("SELECT stream_id FROM wh_perspective_cursors ORDER BY stream_id OFFSET 7 LIMIT 1");
    await host.ExecuteAsync("SET session_replication_role = replica");
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", stream));
    await host.ExecuteAsync("SET session_replication_role = origin");

    var found = await host.AuditAsync(onDemand: true);

    await Assert.That(found).IsEquivalentTo([(stream, AuditedStoreHost.PERSPECTIVE)]);
  }

  [Test]
  public async Task ARestartAtEveryAudit_StillReadsTheWholeStore_AndFindsTheGapAtItsEndAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions, new StreamIntegrityOptions {
      AuditIntervalMinutes = 60,
      MaxCoverageWalkStreamsPerQuery = 1,
      CoverageWalkBudgetPerAudit = TimeSpan.FromSeconds(1),
    });
    await host.AppendAsync(streams: 8);
    var gap = (await host.AppendAsync(streams: 1, folded: false))[0];
    host.Clock.AutoAdvanceAmount = TimeSpan.FromSeconds(1);   // every look at the clock: each part of an audit is one query

    List<(Guid, string)> found = [];
    var audits = 0;
    while (found.Count == 0 && audits < 20) {
      found.AddRange(await host.AuditAsync());
      audits++;
      host.Restart();
    }

    await Assert.That(found).IsEquivalentTo([(gap, AuditedStoreHost.PERSPECTIVE)])
      .Because($"each process goes on where the last one stopped, and after {audits} audit(s) the last of nine streams was read");
  }

  private static async Task<long> _quietAuditAsync(AuditedStoreHost host) {
    var before = await host.BuffersAsync();
    var reported = await host.AuditAsync();
    await Assert.That(reported).IsEmpty();
    return await host.BuffersAsync() - before;
  }

  /// <summary>Twenty folded streams, and audits until the store is verified.</summary>
  private async Task<AuditedStoreHost> _verifiedAsync() {
    var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await host.AppendAsync(streams: 20, eventsEach: 3);
    await Assert.That(await host.AuditAsync()).IsEmpty();
    await Assert.That(await host.AuditAsync()).IsEmpty();
    return host;
  }
}
