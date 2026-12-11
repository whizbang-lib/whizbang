// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994, question 2c (owner decision): after the switch to stream order rule 2 is rolled back by the release before it
/// (started once with the platform's lossy rollback allowed), that release's own re-sequence finds each stream this release
/// stored in origin stream version order and stores it back in commit sequence order, its rule, through the definitions
/// the rollback restored.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#rolling-the-image-back-after-the-switch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  [Test]
  public async Task AfterTheSwitchIsRolledBack_TheReleaseBeforeIt_StoresAStreamOrderedByRuleTwo_BackInItsOwnOrderAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (created, update, _) = _threeIds();
    await _seedVersionedAsync(conn, stream, _originA, new Versioned(update, 1, 298_355, 49), new Versioned(created, 2, 306_060, 1));
    _ = await StreamOrderSwitchFixture.OpenTheSwitchAsync(conn);
    _ = await _resequencer().ResequenceAsync(_request());
    var underRuleTwo = await _orderAsync(conn, stream);

    var older = await StreamOrderSwitchFixture.MakeTheReleaseBeforeTheSwitchAsync(conn);
    var verdict = await StreamOrderSwitchFixture.AssessAsync(conn, older, StreamOrderSwitchFixture.AllowLossyPlatformRollback);
    await Assert.That(verdict.Verdict).IsEqualTo(Whizbang.Core.Startup.StartupVerdict.Migrate).Because(verdict.Reason);
    _ = await StreamOrderSwitchFixture.RollBackAsync(ConnectionString, older, verdict);

    // The release before the switch: its window, its planner (rule 1) and its apply, as the rollback left them.
    var marked = new List<Guid>();
    await using (var window = new NpgsqlCommand("SELECT stream_id FROM wh_received_stream_order_window($1, 1000) WHERE out_of_order", conn)) {
      window.Parameters.AddWithValue(Guid.Empty);
      await using var reader = await window.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        marked.Add(reader.GetGuid(0));
      }
    }
    StoredStreamEvent[] stored = [
      new(created, 1, _originA, 306_060) { OriginStreamVersion = 1 },
      new(update, 2, _originA, 298_355) { OriginStreamVersion = 49 }];
    var plan = ReceivedStreamOrder.Resequence(stored, StreamOrderRule.SequenceFirst);
    string outcome;
    await using (var tx = await conn.BeginTransactionAsync()) {
      outcome = await _applyAsync(conn, tx, stream, [.. plan.Select(m => m.EventId)],
        [.. plan.Select(m => (int)m.FromVersion)], [.. plan.Select(m => (int)m.ToVersion)]);
      await tx.CommitAsync();
    }

    await Assert.That(underRuleTwo).IsEquivalentTo([created, update], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("precondition: this release stored the stream in origin stream version order");
    await Assert.That(marked).Contains(stream).Because("the restored window finds the stream out of commit sequence order");
    await Assert.That(outcome).IsEqualTo("resequenced");
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([update, created], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the release before the switch stores the stream in its own order, by commit sequence");
  }
}
