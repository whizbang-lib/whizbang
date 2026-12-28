// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3378: the count of the streams that wait for the end-of-life step (migration 1830): the streams the due pick and the
/// policy pick would return with no limit, up to a cap, and when the first of them came due. It reads the lifecycle ledger
/// and, for a run, its closed claim; it writes nothing.
/// </summary>
/// <docs>operations/observability/metrics#stream-end-of-life</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1830_TheStreamsPastTheirPolicyAreCounted.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class StreamPolicyBacklogSqlTests : EFCoreTestBase {
  private const string ORDER = "Whizbang.Tests.BacklogOrder";
  private const string OTHER = "Whizbang.Tests.BacklogOther";
  private static readonly DateTimeOffset _t0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

  [Before(Test)]
  public async Task DeclareNoRunsAsync() {
    _ = await _ledger().DeclareRunStreamsAsync([], [], 500, _t0);
    await OpenStreamIndex.BuildAsync(ConnectionString);
  }

  private IStreamDispositionLedger _ledger() =>
    new PostgresStreamDispositionLedger(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  private static StreamEndOfLifePolicy _policy(TimeSpan? idle = null, TimeSpan? age = null, long? keep = null, long? cap = null) =>
    new(ORDER, idle, age, keep, cap, StreamLifecycleAction.Archive);

  private async Task<StreamDispositionBacklog> _backlogAsync(DateTimeOffset now, int cap, params StreamEndOfLifePolicy[] policies) =>
    (await _ledger().GetBacklogAsync(policies, now, cap))!;

  // One ledger row, as the append path leaves one; every test names only what it is about.
  private async Task<Guid> _rowAsync(string type = ORDER, DateTimeOffset? first = null, DateTimeOffset? bucket = null, long version = 1, long bytes = 10,
      string state = "Active", DateTimeOffset? sealedAt = null, DateTimeOffset? due = null) {
    var stream = Guid.CreateVersion7();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, approx_bytes, state, sealed_at, disposition_due_at) " +
      "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", connection) {
      Parameters = {
        new() { Value = stream }, new() { Value = type }, new() { Value = first ?? (bucket < _t0 ? bucket.Value : _t0) }, new() { Value = bucket ?? _t0 }, new() { Value = version },
        new() { Value = bytes }, new() { Value = state },
        new() { Value = (object?)sealedAt ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz },
        new() { Value = (object?)due ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz },
      },
    };
    _ = await command.ExecuteNonQueryAsync();
    return stream;
  }

  [Test]
  public async Task NothingPastItsPolicy_IsAZeroCount_NotNoReadingAsync() {
    _ = await _rowAsync();

    await Assert.That(await _backlogAsync(_t0, 10, _policy(idle: TimeSpan.FromDays(30)))).IsEqualTo(new StreamDispositionBacklog(new PendingRows(0, false), null));
    await Assert.That(await _backlogAsync(_t0, 10)).IsEqualTo(new StreamDispositionBacklog(new PendingRows(0, false), null));
  }

  [Test]
  public async Task ItCountsExactlyWhatThePicksWouldReturn_EachTriggerOnceAsync() {
    var month = TimeSpan.FromDays(30);
    _ = await _rowAsync(bucket: _t0 - month - TimeSpan.FromHours(1));                              // idle for exactly the ttl
    _ = await _rowAsync(bucket: _t0 - month);                                                       // its last hour is not over
    _ = await _rowAsync(first: _t0.AddDays(-365));                                                  // as old as the age allows
    _ = await _rowAsync(version: 9);                                                                // over the version cap
    _ = await _rowAsync(version: 5);                                                                // at it
    _ = await _rowAsync(type: OTHER, first: _t0.AddYears(-3), bucket: _t0 - (3 * month), version: 99); // no policy
    _ = await _rowAsync(state: "Sealed", sealedAt: _t0.AddDays(-9), due: _t0);                       // its grace is over
    _ = await _rowAsync(state: "Sealed", sealedAt: _t0, due: _t0.AddSeconds(1));                      // not yet
    _ = await _rowAsync(bucket: _t0 - (3 * month), due: _t0.AddDays(1));                              // put off for a day
    _ = await _rowAsync(state: "Archived", due: _t0.AddDays(-1));                                     // gone: only its schedule is left
    var policy = _policy(idle: month, age: TimeSpan.FromDays(365), keep: 5);

    var backlog = await _backlogAsync(_t0, 100, policy);
    var picked = await _ledger().GetPolicyCandidatesAsync([policy], _t0, 100);

    await Assert.That(picked.Count).IsEqualTo(3).Because("precondition: idle, age and version cap pick one each");
    await Assert.That(backlog.Waiting).IsEqualTo(new PendingRows(picked.Count + 1, false));
  }

  [Test]
  public async Task TheTenantByteCap_IsCountedAsItIsPickedAsync() {
    _ = await _rowAsync(bucket: _t0.AddHours(-3), bytes: 400);
    _ = await _rowAsync(bucket: _t0.AddHours(-2), bytes: 300);
    _ = await _rowAsync(bucket: _t0.AddHours(-1), bytes: 300);

    await Assert.That(await _backlogAsync(_t0, 100, _policy(cap: 600))).IsEqualTo(new StreamDispositionBacklog(new PendingRows(1, false), null))
      .Because("a cap names no time a stream came due");
    await Assert.That((await _backlogAsync(_t0, 100, _policy(cap: 1000))).Waiting.Rows).IsEqualTo(0L);
  }

  [Test]
  public async Task TheOldest_IsWhenTheFirstCameDue_ByWhicheverPathItCameAsync() {
    var month = TimeSpan.FromDays(30);
    _ = await _rowAsync(bucket: _t0.AddDays(-40));
    _ = await _rowAsync(version: 9);
    var idleOnly = await _backlogAsync(_t0, 100, _policy(idle: month, keep: 5));
    _ = await _rowAsync(first: _t0.AddDays(-400));
    var aged = await _backlogAsync(_t0, 100, _policy(idle: month, age: TimeSpan.FromDays(365), keep: 5));
    _ = await _rowAsync(state: "Sealed", sealedAt: _t0.AddDays(-90), due: _t0.AddDays(-80));
    var graced = await _backlogAsync(_t0, 100, _policy(idle: month, age: TimeSpan.FromDays(365), keep: 5));

    await Assert.That(idleOnly.OldestDueAt).IsEqualTo(_t0.AddDays(-10).AddHours(1));
    await Assert.That(aged.OldestDueAt).IsEqualTo(_t0.AddDays(-35));
    await Assert.That(graced.OldestDueAt).IsEqualTo(_t0.AddDays(-80));
    await Assert.That(graced.Waiting.Rows).IsEqualTo(4L);
  }

  [Test]
  public async Task TheCount_StopsAtTheCap_AndSaysSo_AndAtExactlyTheCapDoesNotAsync() {
    for (var i = 0; i < 3; i++) {
      _ = await _rowAsync(bucket: _t0.AddDays(-40));
      _ = await _rowAsync(state: "Sealed", sealedAt: _t0.AddDays(-9), due: _t0.AddMinutes(-i));
    }
    var policy = _policy(idle: TimeSpan.FromDays(30));

    await Assert.That((await _backlogAsync(_t0, 4, policy)).Waiting).IsEqualTo(new PendingRows(4, true));
    await Assert.That((await _backlogAsync(_t0, 6, policy)).Waiting).IsEqualTo(new PendingRows(6, false));
  }

  [Test]
  public async Task AnOpenRun_IsNotWaiting_UntilItsClosedClaimExistsAsync() {
    var run = await _rowAsync(bucket: _t0.AddDays(-40));
    var policy = _policy(idle: TimeSpan.FromDays(30)) with { ClosedClaimKeyPrefixes = ["backlog-closed:"] };

    var open = await _backlogAsync(_t0, 10, policy);
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      await using var claim = new NpgsqlCommand("INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id) VALUES ($1, $2)", connection) {
        Parameters = { new() { Value = $"backlog-closed:{run}" }, new() { Value = Guid.CreateVersion7() } },
      };
      _ = await claim.ExecuteNonQueryAsync();
    }
    var closed = await _backlogAsync(_t0, 10, policy);

    await Assert.That(open.Waiting.Rows).IsEqualTo(0L).Because("no policy ends an open run, however old, so it does not wait for one");
    await Assert.That(closed.Waiting.Rows).IsEqualTo(1L);
  }

  /// <summary>
  /// What the count costs, from its own plan, with every stream of the ledger waiting: a capped count stops reading where the
  /// cap is reached; and with no policy it reads only the due streams' partial index, never the ledger. What it costs when
  /// little waits is StreamPolicyPickCostSqlTests' to say.
  /// </summary>
  [Test]
  public async Task ItsReads_StopAtTheCap_AndWithNoPolicyTheLedgerIsNotScannedAsync(CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using (var seed = new NpgsqlCommand(
        "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) " +
        "SELECT gen_random_uuid(), $1, $2, $2, 1 FROM generate_series(1, 20000)", connection) {
      Parameters = { new() { Value = ORDER }, new() { Value = _t0.AddDays(-400) } },
    }) {
      _ = await seed.ExecuteNonQueryAsync(cancellationToken);
    }
    await using (var analyze = new NpgsqlCommand("ANALYZE wh_stream_lifecycle", connection)) {
      _ = await analyze.ExecuteNonQueryAsync(cancellationToken);
    }
    await using var size = new NpgsqlCommand("SELECT pg_relation_size('wh_stream_lifecycle') / current_setting('block_size')::bigint", connection);
    var ledgerPages = (long)(await size.ExecuteScalarAsync(cancellationToken))!;
    await using var sessions = NpgsqlDataSource.Create(ConnectionString);
    var reads = new System.Collections.Concurrent.ConcurrentQueue<long>();
    IStreamDispositionLedger ledger = new PostgresStreamDispositionLedger(StatementWorkProbe.MeteredSessions(sessions, "wh_stream_policy_backlog", reads));

    var full = await ledger.GetBacklogAsync([_policy(idle: TimeSpan.FromDays(30))], _t0, 100_000, cancellationToken);
    var capped = await ledger.GetBacklogAsync([_policy(idle: TimeSpan.FromDays(30))], _t0, 100, cancellationToken);
    var none = await ledger.GetBacklogAsync([], _t0, 100_000, cancellationToken);

    await Assert.That(full!.Waiting).IsEqualTo(new PendingRows(20_000, false));
    await Assert.That(capped!.Waiting).IsEqualTo(new PendingRows(100, true));
    await Assert.That(none!.Waiting.Rows).IsEqualTo(0L);
    var measured = reads.ToArray();
    await Assert.That(measured.Length).IsEqualTo(3);
    await Assert.That(measured[0]).IsBetween(ledgerPages, ledgerPages + 100).Because("with every stream waiting, the whole count is one pass over them and the index's pages");
    await Assert.That(measured[1]).IsLessThan(ledgerPages / 2).Because("a capped count stops where the cap is reached");
    await Assert.That(measured[2]).IsLessThan(10L);
  }
}
