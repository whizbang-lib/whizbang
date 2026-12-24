// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.RunRequests;
using Whizbang.Tests.PostgresNotifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.RunRequests;

/// <summary>
/// #3290: <c>wh_run_requests</c> carries each on-demand run (migration 1595). A request is recorded once per id, coalesces
/// with an open request for the same work, is claimed by the duty holder under a lease (reclaimed once the lease lapses),
/// ends with each task's outcome on the same row, and rolls off under the Queues retention once finished.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1595_AnOperatorRunsScheduledWorkOnDemand.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/RunRequests/PostgresRunRequestStore.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class RunRequestStoreSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _lease = TimeSpan.FromMinutes(15);
  private static readonly Guid _holder = Guid.Parse("05000000-0000-0000-0000-0000000000a1");
  private static readonly Guid _peer = Guid.Parse("05000000-0000-0000-0000-0000000000b2");

  private PostgresRunRequestStore _store() =>
    new(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public"));

  private static Guid _id(int n) => Guid.Parse($"05000000-0000-0000-0000-{n:000000000000}");

  private static RunRequestSubmission _maintenance(Guid id, params string[] targets) =>
    new() { RequestId = id, Kind = RunRequestKinds.MAINTENANCE, Targets = targets, Reason = "confirm a fix", RequestedBy = "operator-a" };

  private static RunRequestClaim _claim(Guid owner, DateTimeOffset now, bool waiting = false, int max = 10) =>
    new(owner, StartupDuties.MAINTAINER, waiting, now, _lease, max);

  [Test]
  public async Task Submit_RecordsAPendingRequest_AndARedeliveredOneRecordsNothingNewAsync() {
    var store = _store();

    var first = await store.SubmitAsync(_maintenance(_id(1), "operational_retention", "perform_maintenance") with {
      ReportBack = true,
      OriginServiceId = null,
    }, _t0, CancellationToken.None);
    var again = await store.SubmitAsync(_maintenance(_id(1), "anything-else"), _t0.AddMinutes(1), CancellationToken.None);

    await Assert.That(first.Recorded).IsTrue();
    var row = first.Request;
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(row.Kind).IsEqualTo(RunRequestKinds.MAINTENANCE);
    await Assert.That(row.TargetRole).IsEqualTo(StartupDuties.MAINTAINER);
    await Assert.That(row.Targets).IsEquivalentTo(["operational_retention", "perform_maintenance"]);
    await Assert.That(row.ReportBack).IsTrue();
    await Assert.That(row.Reason).IsEqualTo("confirm a fix");
    await Assert.That(row.RequestedBy).IsEqualTo("operator-a");
    await Assert.That(row.RequestedAt).IsEqualTo(_t0);
    await Assert.That(row.Results).IsEmpty();
    await Assert.That(again.Recorded).IsFalse().Because("a redelivered command under the same id is the same request");
    await Assert.That(again.Request.Targets).IsEquivalentTo(row.Targets).Because("the first recording stands");
    await Assert.That(await _countAsync()).IsEqualTo(1);
  }

  [Test]
  public async Task Submit_RingsTheRunRequestDoorbellAtCommitAsync() {
    await using var listener = new NpgsqlConnection(ConnectionString);
    await listener.OpenAsync();
    string? payload = null;
    listener.Notification += (_, e) => payload = e.Payload;
    await using (var listen = new NpgsqlCommand("LISTEN wh_run_request", listener)) {
      await listen.ExecuteNonQueryAsync();
    }

    await _store().SubmitAsync(_maintenance(_id(2)), _t0, CancellationToken.None);
    var delivered = await PgNotificationWait.TryWaitAsync(listener, TimeSpan.FromSeconds(30), CancellationToken.None);

    await Assert.That(delivered).IsNotNull().Because("the submit commits its NOTIFY with it");
    await Assert.That(payload).IsEqualTo(_id(2).ToString()).Because("every instance's maintenance worker wakes on it; only the holder claims");
  }

  [Test]
  public async Task Submit_ARefusal_IsRecordedEnded_WithItsReasonAsync() {
    var row = (await _store().SubmitAsync(_maintenance(_id(3), "no-such-task") with { RefusedBecause = "unknown maintenance name(s): no-such-task" },
      _t0, CancellationToken.None)).Request;

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error).IsEqualTo("unknown maintenance name(s): no-such-task");
    await Assert.That(row.CompletedAt).IsEqualTo(_t0);
    await Assert.That(row.Results).IsEmpty();
    await Assert.That(await _store().ClaimAsync(_claim(_holder, _t0), CancellationToken.None)).IsEmpty()
      .Because("a refused request is never claimed");
  }

  [Test]
  public async Task Submit_ARequestForOpenWork_CoalescesWithIt_AndEndsWithItAsync() {
    var store = _store();
    var origin = Guid.Parse("0a000000-0000-0000-0000-00000000000a");
    var primary = (await store.SubmitAsync(_maintenance(_id(10), "perform_maintenance"), _t0, CancellationToken.None)).Request;
    var same = (await store.SubmitAsync(_maintenance(_id(11), "perform_maintenance") with { ReportBack = true }, _t0.AddSeconds(1),
      CancellationToken.None)).Request;
    var otherNames = (await store.SubmitAsync(_maintenance(_id(12), "operational_retention"), _t0.AddSeconds(2), CancellationToken.None)).Request;
    var passesOver = (await store.SubmitAsync(_maintenance(_id(13), "perform_maintenance") with { SkipIdleGate = true }, _t0.AddSeconds(3),
      CancellationToken.None)).Request;
    var withOrigin = (await store.SubmitAsync(new RunRequestSubmission {
      RequestId = _id(14),
      Kind = RunRequestKinds.INTEGRITY,
      Targets = ["deep-audit"],
      OriginServiceId = origin,
    }, _t0.AddSeconds(4), CancellationToken.None)).Request;

    await Assert.That(same.CoalescedInto).IsEqualTo(primary.RequestId);
    await Assert.That(same.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(otherNames.CoalescedInto).IsNull().Because("other names are other work");
    await Assert.That(passesOver.CoalescedInto).IsNull().Because("passing over the idle gate is a different request");
    await Assert.That(withOrigin.OriginServiceId).IsEqualTo(origin);

    var claimed = await store.ClaimAsync(_claim(_holder, _t0.AddMinutes(1)), CancellationToken.None);
    await Assert.That(claimed.Select(c => c.RequestId)).IsEquivalentTo([primary.RequestId, otherNames.RequestId, passesOver.RequestId, withOrigin.RequestId])
      .Because("a coalesced request is never claimed on its own");
    await Assert.That((await store.GetAsync(same.RequestId, CancellationToken.None))!.Status).IsEqualTo(RunRequestStatus.Running)
      .Because("it moves with the request it joined");
    var duringRun = (await store.SubmitAsync(_maintenance(_id(15), "perform_maintenance"), _t0.AddMinutes(2), CancellationToken.None)).Request;
    await Assert.That(duringRun.CoalescedInto).IsEqualTo(primary.RequestId).Because("a request for work already running coalesces too");
    await Assert.That(duringRun.Status).IsEqualTo(RunRequestStatus.Running);

    var ended = await store.CompleteAsync(new RunRequestCompletion(primary.RequestId, _holder, RunRequestStatus.Done,
      [new RunTaskResult("perform_maintenance", RunTaskOutcome.Ran, 12)], null, _t0.AddMinutes(3)), CancellationToken.None);

    await Assert.That(ended.Select(e => e.RequestId)).IsEquivalentTo([primary.RequestId, same.RequestId, duringRun.RequestId]);
    var follower = (await store.GetAsync(same.RequestId, CancellationToken.None))!;
    await Assert.That(follower.Status).IsEqualTo(RunRequestStatus.Done);
    await Assert.That(follower.Results.Single().Name).IsEqualTo("perform_maintenance");
    await Assert.That(follower.ReportBack).IsTrue().Because("each coalesced request keeps its own report-back choice");
    var next = (await store.SubmitAsync(_maintenance(_id(16), "perform_maintenance"), _t0.AddMinutes(4), CancellationToken.None)).Request;
    await Assert.That(next.CoalescedInto).IsNull().Because("once the work has ended, a new request runs it again");
  }

  [Test]
  public async Task Claim_TakesThePendingRequestsOldestFirst_AndNeverTheSameOneTwiceAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(21), "b") with { SkipIdleGate = true }, _t0.AddSeconds(2), CancellationToken.None);
    await store.SubmitAsync(_maintenance(_id(20), "a") with { SkipIdleGate = true }, _t0, CancellationToken.None);
    await store.SubmitAsync(_maintenance(_id(22), "c") with { SkipIdleGate = true }, _t0.AddSeconds(4), CancellationToken.None);

    var first = await store.ClaimAsync(_claim(_holder, _t0.AddMinutes(1), max: 2), CancellationToken.None);
    var second = await store.ClaimAsync(_claim(_peer, _t0.AddMinutes(1)), CancellationToken.None);

    await Assert.That(first.Select(r => r.RequestId)).IsEquivalentTo([_id(20), _id(21)]);
    await Assert.That(first.All(r => r.Status == RunRequestStatus.Running && r.ClaimedBy == _holder)).IsTrue();
    await Assert.That(first[0].StartedAt).IsEqualTo(_t0.AddMinutes(1));
    await Assert.That(first[0].LeaseUntil).IsEqualTo(_t0.AddMinutes(1) + _lease);
    await Assert.That(second.Select(r => r.RequestId)).IsEquivalentTo([_id(22)]).Because("a claimed request is not claimed again");
  }

  [Test]
  public async Task Claim_ARunningRequestPastItsLease_IsReclaimed_AndOneInsideItIsNotAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(30)) with { SkipIdleGate = true }, _t0, CancellationToken.None);
    await store.ClaimAsync(_claim(_holder, _t0), CancellationToken.None);

    var inside = await store.ClaimAsync(_claim(_peer, _t0 + _lease - TimeSpan.FromSeconds(1)), CancellationToken.None);
    var past = await store.ClaimAsync(_claim(_peer, _t0 + _lease + TimeSpan.FromSeconds(1)), CancellationToken.None);

    await Assert.That(inside).IsEmpty().Because("the holder may still be running it");
    await Assert.That(past.Single().ClaimedBy).IsEqualTo(_peer).Because("a holder that died mid-run leaves it to be reclaimed");
  }

  [Test]
  public async Task Claim_ARequestThatWaitsForTheIdleGate_IsClaimedOnlyWhenTheGateAdmittedAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(40)) with { WaitsForIdleGate = true }, _t0, CancellationToken.None);

    var everyTick = await store.ClaimAsync(_claim(_holder, _t0), CancellationToken.None);
    var admitted = await store.ClaimAsync(_claim(_holder, _t0, waiting: true), CancellationToken.None);

    await Assert.That(everyTick).IsEmpty();
    await Assert.That(admitted.Single().RequestId).IsEqualTo(_id(40));
    await Assert.That(admitted.Single().WaitsForIdleGate).IsTrue();
  }

  [Test]
  public async Task Waiting_SaysWhetherAClaimWouldTakeARequestNowAsync() {
    var store = _store();
    await Assert.That(await store.AnyWaitingAsync(StartupDuties.MAINTAINER, true, _t0, CancellationToken.None)).IsFalse();
    await store.SubmitAsync(_maintenance(_id(50)) with { WaitsForIdleGate = true }, _t0, CancellationToken.None);

    await Assert.That(await store.AnyWaitingAsync(StartupDuties.MAINTAINER, true, _t0, CancellationToken.None)).IsTrue();
    await Assert.That(await store.AnyWaitingAsync(StartupDuties.MAINTAINER, false, _t0, CancellationToken.None)).IsFalse();
    await store.ClaimAsync(_claim(_holder, _t0, waiting: true), CancellationToken.None);
    await Assert.That(await store.AnyWaitingAsync(StartupDuties.MAINTAINER, true, _t0, CancellationToken.None)).IsFalse();
    await Assert.That(await store.AnyWaitingAsync(StartupDuties.MAINTAINER, true, _t0 + _lease + TimeSpan.FromSeconds(1), CancellationToken.None))
      .IsTrue().Because("past the lease the request is waiting again");
  }

  [Test]
  public async Task RenewLease_ExtendsTheOwnersClaim_AndNoOneElsesAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(60)) with { SkipIdleGate = true }, _t0, CancellationToken.None);
    await store.ClaimAsync(_claim(_holder, _t0), CancellationToken.None);

    var renewed = await store.RenewLeaseAsync(_id(60), _holder, _t0.AddHours(1), CancellationToken.None);
    var stranger = await store.RenewLeaseAsync(_id(60), _peer, _t0.AddHours(2), CancellationToken.None);

    await Assert.That(renewed).IsTrue();
    await Assert.That(stranger).IsFalse();
    await Assert.That((await store.GetAsync(_id(60), CancellationToken.None))!.LeaseUntil).IsEqualTo(_t0.AddHours(1));
  }

  [Test]
  public async Task Complete_RecordsEachTasksOutcome_AndEndsTheCoalescedRequestsWithItAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(70), "a", "b") with { SkipIdleGate = true }, _t0, CancellationToken.None);
    await store.ClaimAsync(_claim(_holder, _t0), CancellationToken.None);
    IReadOnlyList<RunTaskResult> results = [
      new("a", RunTaskOutcome.Ran, 5), new("b", RunTaskOutcome.Failed, 7, "b broke"), new("c", RunTaskOutcome.Skipped, 0, "off"),
      new("d", RunTaskOutcome.Refused, 0, "outside the window"),
    ];

    var ended = await store.CompleteAsync(new RunRequestCompletion(_id(70), _holder, RunRequestStatus.Failed, results, "failed: b",
      _t0.AddMinutes(2)), CancellationToken.None);

    var row = ended.Single();
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Failed);
    await Assert.That(row.Error).IsEqualTo("failed: b");
    await Assert.That(row.CompletedAt).IsEqualTo(_t0.AddMinutes(2));
    await Assert.That(row.LeaseUntil).IsNull();
    await Assert.That(row.Results).IsEquivalentTo(results);
    await Assert.That((await store.GetAsync(_id(70), CancellationToken.None))!.Results).IsEquivalentTo(results)
      .Because("the outcome is readable afterwards, from the row");
  }

  [Test]
  public async Task Complete_ByAnOwnerWhoseClaimWasTaken_ChangesNothingAsync() {
    var store = _store();
    await store.SubmitAsync(_maintenance(_id(80)) with { SkipIdleGate = true }, _t0, CancellationToken.None);
    await store.ClaimAsync(_claim(_holder, _t0), CancellationToken.None);
    await store.ClaimAsync(_claim(_peer, _t0 + _lease + TimeSpan.FromSeconds(1)), CancellationToken.None);

    var late = await store.CompleteAsync(new RunRequestCompletion(_id(80), _holder, RunRequestStatus.Done, [], null, _t0.AddHours(1)),
      CancellationToken.None);

    await Assert.That(late).IsEmpty();
    var row = (await store.GetAsync(_id(80), CancellationToken.None))!;
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Running);
    await Assert.That(row.ClaimedBy).IsEqualTo(_peer);
    await Assert.That(await store.GetAsync(_id(81), CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task AFinishedRequest_RollsOffPastTheQueuesRetention_AndAnOpenOneStaysAsync() {
    var store = _store();
    // One instant drives both the submissions and the sweep, so no clock is read.
    var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    await store.SubmitAsync(_maintenance(_id(90)) with { RefusedBecause = "old refusal" }, now.AddDays(-10), CancellationToken.None);
    await store.SubmitAsync(_maintenance(_id(91)) with { RefusedBecause = "recent refusal" }, now.AddDays(-1), CancellationToken.None);
    await store.SubmitAsync(_maintenance(_id(92)) with { SkipIdleGate = true }, now.AddDays(-30), CancellationToken.None);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT rows_expired, rows_remaining FROM wh_sweep_operational_retention(@now, '{"Queues": 432000}'::jsonb, 100)
      WHERE table_name = 'wh_run_requests'
      """;
    cmd.Parameters.AddWithValue("now", now);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    var (expired, remaining) = (reader.GetInt32(0), reader.GetInt64(1));

    await Assert.That(expired).IsEqualTo(1).Because("a finished request past the five-day rest goes");
    await Assert.That(remaining).IsEqualTo(1).Because("the recent finished one rests; the open one is work and is not counted");
    await Assert.That(await store.GetAsync(_id(92), CancellationToken.None)).IsNotNull().Because("a pending request is never removed");
  }

  private async Task<long> _countAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM wh_run_requests", conn);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }
}
