// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3154: "committed after a start" has one rule in each language, <c>CollectiveReplayStart.FollowsStart</c> in C# (the
/// replay's folds) and <c>wh_collective_follows_start</c> in SQL (the live lookup for a missed fan-out, migration 1450).
/// They once each fell back to comparing ids for an unstamped side, and a fan-out derived from an older cause was then read
/// as before the key on both sides while the stamper put it after. This holds the two to the same answer on every case
/// the rule distinguishes: a named or unnamed start, stamped or not, against an event stamped or not, below, at and above it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/CollectiveReplayStart.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1450_AFanOutFollowsTheKeyByCommitOrderAlone.sql</code-under-test>
/// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveFollowsStartAgreementTests : EFCoreTestBase {
  private static readonly long?[] _sequences = [null, 0, 1, 2, 3];
  private static readonly bool[] _namings = [false, true];

  [Test]
  public async Task FollowsStart_InCSharpAndInSql_AgreeOnEveryCaseAsync() {
    var cases = (from named in _namings
                 from start in _sequences
                 from commit in _sequences
                 select (Named: named, Start: start, Commit: commit)).ToList();

    var sql = await _sqlAnswersAsync(cases);
    var disagreements = cases.Select((c, i) => (Case: c, CSharp: CollectiveReplayStart.FollowsStart(c.Named, c.Start, c.Commit), Sql: sql[i]))
      .Where(r => r.CSharp != r.Sql)
      .Select(r => $"named={r.Case.Named} start={_text(r.Case.Start)} commit={_text(r.Case.Commit)}: C# {r.CSharp}, SQL {r.Sql}")
      .ToList();

    await Assert.That(sql.Count).IsEqualTo(cases.Count).Because("precondition: SQL answered every case");
    await Assert.That(disagreements).IsEmpty().Because(string.Join(" | ", disagreements));
    // The rule itself, so both sides agreeing on another rule fails too.
    await Assert.That(sql.Count(answer => !answer)).IsEqualTo(
      cases.Count(c => c.Named && c.Commit is long stamped && !(c.Start is long s && stamped > s)))
      .Because("only a stamped event at or below a stamped start, or any stamped event against an unstamped one, does not follow");
  }

  /// <summary>
  /// The start as each side names it: the replay's <see cref="CollectiveReplayStart"/> from its event and sequence, and
  /// the lookup's arguments as <c>FanOutMisses</c> passes them (a start is named by a sequence or an event id).
  /// </summary>
  [Test]
  public async Task AStartsFollows_AndTheLookupsNaming_AgreeOnEveryCaseAsync() {
    var eventId = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddYears(50));
    var cases = (from named in _namings
                 from start in _sequences
                 from commit in _sequences
                 select (EventId: named ? eventId : (Guid?)null, Start: start, Commit: commit)).ToList();

    var sql = await _sqlAnswersAsync([.. cases.Select(c => (Named: c.EventId is not null || c.Start is not null, c.Start, c.Commit))]);
    var disagreements = cases.Where((c, i) => new CollectiveReplayStart("tenant-a", c.EventId, c.Start).FollowsCommitSequence(c.Commit) != sql[i])
      .Select(c => $"event={c.EventId is not null} start={_text(c.Start)} commit={_text(c.Commit)}")
      .ToList();

    await Assert.That(disagreements).IsEmpty().Because(string.Join(" | ", disagreements));
  }

  private static string _text(long? sequence) =>
    sequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";

  private async Task<List<bool>> _sqlAnswersAsync(List<(bool Named, long? Start, long? Commit)> cases) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT wh_collective_follows_start(c.named, c.start_sequence, c.commit_sequence) "
      + "FROM unnest(@named, @starts, @commits) WITH ORDINALITY AS c(named, start_sequence, commit_sequence, n) ORDER BY c.n", conn);
    cmd.Parameters.Add(new NpgsqlParameter("named", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = cases.Select(c => c.Named).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("starts", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = cases.Select(c => (object?)c.Start ?? DBNull.Value).ToArray()
    });
    cmd.Parameters.Add(new NpgsqlParameter("commits", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
      Value = cases.Select(c => (object?)c.Commit ?? DBNull.Value).ToArray()
    });
    var answers = new List<bool>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      answers.Add(reader.GetBoolean(0));
    }
    return answers;
  }
}
