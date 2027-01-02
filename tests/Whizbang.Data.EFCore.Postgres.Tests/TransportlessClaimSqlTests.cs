// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// An instance with no transport registered leases only the outbox rows it can deliver (#3426).
/// </summary>
/// <remarks>
/// <para>
/// Such an instance delivers a row with no destination itself (a schedule occurrence to its own receptors, any other by
/// completing it, #3408). A row that has a destination needs a transport. Its claim leased those too: it could not send
/// them, an instance of the same service that has a transport could not take them while the lease lived, and every
/// claim charged the row an attempt. Each caller now says whether it has a transport (<c>p_has_transport</c>), and one
/// that has none does not read, walk, lease or charge a row that needs one, in the claim, in the drain's fetch gate and
/// in the continuation; the rows behind such a row on its stream are the stream's next ones for it.
/// </para>
/// <para>
/// A caller that says nothing, and one that says it has a transport, claim exactly as before: the tests assert the same
/// rows and, for the claim's plan, that no test of a row's destination is left in it.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#an-instance-with-no-transport</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1840_AnInstanceWithNoTransportClaimsOnlyWhatItCanDeliver.sql</code-under-test>
[Category("Shard5")]
public class TransportlessClaimSqlTests : EFCoreTestBase {
  private const string SENT = "test-topic";

  /// <summary>How process_outbox_failures defers a failed row's retry: released, Failed, due later.</summary>
  private const string DEFERRED_RETRY =
    "instance_id = NULL, lease_expiry = NULL, status = status | 32768, scheduled_for = NOW() + INTERVAL '1 hour'";

  /// <summary>A continuation cursor before every row.</summary>
  private static readonly long[] _fromTheStart = [0L];

  private static readonly string[] _planConditions = ["Filter", "Index Cond", "Recheck Cond", "Join Filter", "One-Time Filter"];

  [Test]
  public async Task Claim_AnInstanceWithNoTransport_LeasesOnlyTheRowsWithNoDestination_AndChargesNoOtherAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var sent = await _insertAsync(conn, Guid.NewGuid(), SENT);
    var local = await _insertAsync(conn, Guid.NewGuid(), null);
    var emptyDestination = await _insertAsync(conn, Guid.NewGuid(), "");
    var sentSingleton = await _insertAsync(conn, null, SENT);
    var localSingleton = await _insertAsync(conn, null, null);

    var first = await _claimAsync(conn, instance, hasTransport: false);
    var second = await _claimAsync(conn, instance, hasTransport: false);

    await Assert.That(first).IsEquivalentTo([local, emptyDestination, localSingleton])
      .Because("an instance with no transport takes the rows it can deliver: the ones with no destination");
    await Assert.That(second).IsEmpty().Because("what is left needs a transport, however often the claim runs");
    await Assert.That(await _stateAsync(conn, [sent, sentSingleton])).IsEquivalentTo([(sent, (Guid?)null, 0), (sentSingleton, (Guid?)null, 0)])
      .Because("a row that needs a transport is left unleased and uncharged for an instance that has one");
    await Assert.That(await _stateAsync(conn, [local, emptyDestination, localSingleton]))
      .IsEquivalentTo([(local, (Guid?)instance, 1), (emptyDestination, (Guid?)instance, 1), (localSingleton, (Guid?)instance, 1)]);
  }

  [Test]
  public async Task Claim_AnInstanceWithNoTransport_PassesTheRowsOfAStreamThatNeedATransport_InOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var sentFirst = await _insertAsync(conn, stream, SENT);
    var local2 = await _insertAsync(conn, stream, null);
    var sentBetween = await _insertAsync(conn, stream, SENT);
    var local4 = await _insertAsync(conn, stream, null);
    var local5 = await _insertAsync(conn, stream, null);

    var taken = await _claimAsync(conn, instance, hasTransport: false);
    var fetched = await _fetchAsync(conn, instance, stream, hasTransport: false);

    await Assert.That(taken).IsEquivalentTo([local2, local4, local5])
      .Because("a row this instance never sends is no place in the stream's walk: the rows behind it are the stream's next");
    await Assert.That(fetched).IsEquivalentTo([local2, local4, local5], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the drain's fetch returns what was leased, in the stream's order, past the rows that were left");
    await Assert.That(await _stateAsync(conn, [sentFirst, sentBetween]))
      .IsEquivalentTo([(sentFirst, (Guid?)null, 0), (sentBetween, (Guid?)null, 0)]);
  }

  /// <summary>
  /// Two things hold a stream's later rows back: an earlier row's retry on its way, and an earlier row a vanished
  /// instance still leases. Neither does on an instance with no transport when that earlier row needs one, and both
  /// still do for a caller with a transport.
  /// </summary>
  [Test]
  public async Task Claim_AnInstanceWithNoTransport_IsNotHeldBehindARetryOrAVanishedPeersLeaseThatNeedsATransportAsync() {
    var transportless = Guid.CreateVersion7();
    var transported = Guid.CreateVersion7();
    var vanished = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, transportless);
    await _registerAsync(conn, transported);
    await _registerAsync(conn, vanished, "NOW() - INTERVAL '1 hour'");
    var retried = Guid.NewGuid();
    await _setAsync(conn, await _insertAsync(conn, retried, SENT), DEFERRED_RETRY);
    var behindRetry = await _insertAsync(conn, retried, null);
    var leased = Guid.NewGuid();
    await _setAsync(conn, await _insertAsync(conn, leased, SENT), $"instance_id = '{vanished}', lease_expiry = NOW() + INTERVAL '5 minutes'");
    var behindLease = await _insertAsync(conn, leased, null);
    // A retry with no destination is this instance's own to wait for: it holds its stream on either caller.
    var localRetried = Guid.NewGuid();
    await _setAsync(conn, await _insertAsync(conn, localRetried, null), DEFERRED_RETRY);
    var behindLocalRetry = await _insertAsync(conn, localRetried, null);

    var withTransport = await _claimAsync(conn, transported, hasTransport: true);
    var withNone = await _claimAsync(conn, transportless, hasTransport: false);

    await Assert.That(withTransport).IsEmpty()
      .Because("for a caller with a transport the retry and the vanished instance's lease still hold the rows behind them");
    await Assert.That(withNone).IsEquivalentTo([behindRetry, behindLease])
      .Because("a row that needs a transport holds back nothing on an instance that will never send it");
    await Assert.That(await _stateAsync(conn, [behindLocalRetry])).IsEquivalentTo([(behindLocalRetry, (Guid?)null, 0)])
      .Because("a retry with no destination is this instance's to deliver, so the row behind it still waits for it");
  }

  [Test]
  public async Task Claim_AnInstanceWithATransport_ClaimsExactlyAsACallerThatSaysNothingAsync() {
    var saysNothing = Guid.CreateVersion7();
    var saysItHasOne = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, saysNothing);
    await _registerAsync(conn, saysItHasOne);
    var firstStream = Guid.NewGuid();
    List<Guid> first = [await _insertAsync(conn, firstStream, SENT), await _insertAsync(conn, firstStream, null), await _insertAsync(conn, firstStream, SENT)];

    var takenSayingNothing = await _claimAsync(conn, saysNothing, hasTransport: null);

    var secondStream = Guid.NewGuid();
    List<Guid> second = [await _insertAsync(conn, secondStream, SENT), await _insertAsync(conn, secondStream, null), await _insertAsync(conn, secondStream, SENT)];
    var takenSayingSo = await _claimAsync(conn, saysItHasOne, hasTransport: true);

    await Assert.That(takenSayingNothing).IsEquivalentTo(first).Because("a caller built before the parameter claims every row, as before");
    await Assert.That(takenSayingSo).IsEquivalentTo(second).Because("an instance with a transport claims every row, with a destination or without");
    await Assert.That((await _stateAsync(conn, [.. first, .. second])).Select(r => r.Attempts)).IsEquivalentTo(Enumerable.Repeat(1, 6));
  }

  [Test]
  public async Task ClaimWork_FromAnInstanceWithNoTransport_OffersOnlyTheStreamsItCanDeliver_AndChargesNoOtherRowAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var sentStream = Guid.NewGuid();
    var localStream = Guid.NewGuid();
    var mixedStream = Guid.NewGuid();
    var sent = await _insertAsync(conn, sentStream, SENT);
    var local = await _insertAsync(conn, localStream, null);
    var mixedSent = await _insertAsync(conn, mixedStream, SENT);
    var mixedLocal = await _insertAsync(conn, mixedStream, null);

    var offered = await _claimWorkAsync(conn, instance, hasTransport: false);
    var reOffered = await _claimWorkAsync(conn, instance, hasTransport: false);

    await Assert.That(offered).IsEquivalentTo([localStream, mixedStream])
      .Because("the claim hands the drain the streams it leased a row of, and it leased only rows with no destination");
    await Assert.That(reOffered).IsEquivalentTo([localStream, mixedStream])
      .Because("the re-offer returns the streams the instance holds a row of, and it holds none that needs a transport");
    await Assert.That(await _stateAsync(conn, [sent, mixedSent])).IsEquivalentTo([(sent, (Guid?)null, 0), (mixedSent, (Guid?)null, 0)])
      .Because("neither the acquisition nor the re-offer leases or charges a row that needs a transport");
    await Assert.That(await _stateAsync(conn, [local, mixedLocal])).IsEquivalentTo([(local, (Guid?)instance, 1), (mixedLocal, (Guid?)instance, 1)]);
  }

  /// <summary>
  /// The claim of a caller that says nothing, or that it has a transport, is the claim it was: every row, and a plan in
  /// which no test of a row's destination is left (the claim runs under a custom plan, where the parameter is a
  /// constant). The plan of a caller with no transport does carry the test, which is what makes this assertion able to
  /// fail.
  /// </summary>
  [Test]
  public async Task ClaimWork_ACallerThatSaysNothing_ClaimsEveryRow_AsBeforeAsync() {
    var saysNothing = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, saysNothing);
    var sentStream = Guid.NewGuid();
    var localStream = Guid.NewGuid();
    var sent = await _insertAsync(conn, sentStream, SENT);
    var local = await _insertAsync(conn, localStream, null);

    List<Guid> offered = [];
    var plans = await ExecutedPlans.CaptureAsync(conn, async () => offered = await _claimWorkAsync(conn, saysNothing, hasTransport: null));
    await _execAsync(conn, "UPDATE wh_outbox SET instance_id = NULL, lease_expiry = NULL; DELETE FROM wh_active_streams");
    var withTransport = await ExecutedPlans.CaptureAsync(conn, async () => _ = await _claimWorkAsync(conn, saysNothing, hasTransport: true));
    await _execAsync(conn, "UPDATE wh_outbox SET instance_id = NULL, lease_expiry = NULL; DELETE FROM wh_active_streams");
    var withNone = await ExecutedPlans.CaptureAsync(conn, async () => _ = await _claimWorkAsync(conn, saysNothing, hasTransport: false));

    await Assert.That(offered).IsEquivalentTo([sentStream, localStream]);
    await Assert.That((await _stateAsync(conn, [sent, local])).Select(r => r.Attempts)).IsEquivalentTo([2, 3])
      .Because("the first two claims leased both rows; the third, from a caller with no transport, only the one with no destination");
    await Assert.That(_destinationTests(withNone)).IsNotEmpty()
      .Because("the premise: the claim of a caller with no transport tests each row's destination, and the plans show it");
    await Assert.That(_destinationTests(plans)).IsEmpty()
      .Because("for a caller that says nothing the test is planned away: its claim reads no row's destination");
    await Assert.That(_destinationTests(withTransport)).IsEmpty()
      .Because("for a caller with a transport the test is planned away too");
  }

  /// <summary>
  /// Two instances of one service on one database, one with no transport and one with. Rows span both instances'
  /// shares of the partitions, and rows of no partition: a row that needs a transport is never leased or charged by the
  /// instance with none, and is leased by the other wherever the other may claim; a row with no destination (an
  /// occurrence) is leased by whichever instance owns its partition, either of them.
  /// </summary>
  [Test]
  public async Task TwoInstances_OneWithNoTransport_TheRowThatNeedsOneIsClaimedOnlyByTheOther_AndTheOccurrenceByEitherAsync() {
    var transportless = Guid.CreateVersion7();
    var transported = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, transportless);
    await _registerAsync(conn, transported);
    var sentByPartition = new Dictionary<int, Guid>();
    var occurrenceByPartition = new Dictionary<int, Guid>();
    for (var partition = 0; partition < 4; partition++) {
      sentByPartition[partition] = await _insertAsync(conn, Guid.NewGuid(), SENT, partition);
      occurrenceByPartition[partition] = await _insertAsync(conn, Guid.NewGuid(), null, partition);
    }
    var sentOfNoPartition = await _insertAsync(conn, Guid.NewGuid(), SENT, partition: null);

    for (var round = 0; round < 3; round++) {
      _ = await _claimWorkAsync(conn, transportless, hasTransport: false);
      _ = await _claimWorkAsync(conn, transported, hasTransport: true);
    }

    var occurrences = (await _stateAsync(conn, [.. occurrenceByPartition.Values])).ToDictionary(r => r.MessageId);
    var sent = (await _stateAsync(conn, [.. sentByPartition.Values, sentOfNoPartition])).ToDictionary(r => r.MessageId);
    var owners = occurrenceByPartition.ToDictionary(p => p.Key, p => occurrences[p.Value].Holder);
    await Assert.That(owners.Values.Distinct()).IsEquivalentTo(new Guid?[] { transportless, transported })
      .Because("the premise: the rows span both instances' shares, and an occurrence is claimed by whichever owns its partition");
    await Assert.That(sent.Values.Where(r => r.Holder == transportless)).IsEmpty()
      .Because("an instance with no transport never leases a row that needs one");
    await Assert.That(sent[sentOfNoPartition]).IsEqualTo((sentOfNoPartition, (Guid?)transported, 1))
      .Because("a row either instance may claim is claimed by the one that can send it, once");
    foreach (var (partition, owner) in owners) {
      var row = sent[sentByPartition[partition]];
      if (owner == transported) {
        await Assert.That(row).IsEqualTo((row.MessageId, (Guid?)transported, 1));
      } else {
        await Assert.That(row).IsEqualTo((row.MessageId, (Guid?)null, 0))
          .Because("on a partition the instance with no transport owns, the row waits unleased and uncharged for an instance that has one");
      }
    }
  }

  /// <summary>
  /// What becomes of the rows that wait on a partition the instance with no transport owns: they are taken, uncharged
  /// until then, by the instance with a transport as soon as that one owns the partition, here because the other stopped.
  /// </summary>
  [Test]
  public async Task TwoInstances_ARowThatNeedsATransport_OnAPartitionTheInstanceWithNoneOwns_IsTakenByTheOtherOnceItOwnsThePartitionAsync() {
    var transportless = Guid.CreateVersion7();
    var transported = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, transportless);
    await _registerAsync(conn, transported);
    List<Guid> sent = [];
    for (var partition = 0; partition < 4; partition++) {
      sent.Add(await _insertAsync(conn, Guid.NewGuid(), SENT, partition));
    }
    for (var round = 0; round < 3; round++) {
      _ = await _claimWorkAsync(conn, transportless, hasTransport: false);
      _ = await _claimWorkAsync(conn, transported, hasTransport: true);
    }
    var waiting = (await _stateAsync(conn, sent)).Where(r => r.Holder is null).ToList();
    await Assert.That(waiting).IsNotEmpty().Because("the premise: some of the rows are on the share of the instance with no transport");
    await Assert.That(waiting.Select(r => r.Attempts)).IsEquivalentTo(Enumerable.Repeat(0, waiting.Count));

    await _execAsync(conn, $"DELETE FROM wh_service_instances WHERE instance_id = '{transportless}'");
    _ = await _claimWorkAsync(conn, transported, hasTransport: true);

    await Assert.That(await _stateAsync(conn, sent)).IsEquivalentTo(sent.Select(id => (id, (Guid?)transported, 1)))
      .Because("every row that needs a transport ends with the instance that has one, charged its one claim");
  }

  [Test]
  public async Task Fetch_ForAnInstanceWithNoTransport_ARowThatNeedsOneHoldsBackNothing_AndForAnyOtherCallerItStillDoesAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    _ = await _insertAsync(conn, stream, SENT);
    var local2 = await _insertAsync(conn, stream, null);
    await _setAsync(conn, await _insertAsync(conn, stream, SENT), DEFERRED_RETRY);
    var local4 = await _insertAsync(conn, stream, null);
    await _leaseAsync(conn, [local2, local4], instance);

    var withNone = await _fetchAsync(conn, instance, stream, hasTransport: false);
    var sayingNothing = await _fetchAsync(conn, instance, stream, hasTransport: null);
    var withTransport = await _fetchAsync(conn, instance, stream, hasTransport: true);

    await Assert.That(withNone).IsEquivalentTo([local2, local4], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a row that needs a transport, unclaimed or waiting for its retry, is never sent here: it is no gate");
    await Assert.That(sayingNothing).IsEmpty().Because("for every other caller the stream goes out only as a prefix, as before");
    await Assert.That(withTransport).IsEmpty();
  }

  [Test]
  public async Task Fetch_ForAnInstanceWithNoTransport_ARowWithNoDestinationItDoesNotHold_StillHoldsBackWhatFollowsAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var unclaimed = Guid.NewGuid();
    var local1 = await _insertAsync(conn, unclaimed, null);
    _ = await _insertAsync(conn, unclaimed, null);
    var local3 = await _insertAsync(conn, unclaimed, null);
    await _leaseAsync(conn, [local1, local3], instance);
    var retried = Guid.NewGuid();
    await _setAsync(conn, await _insertAsync(conn, retried, null), DEFERRED_RETRY);
    var behindRetry = await _insertAsync(conn, retried, null);
    await _leaseAsync(conn, [behindRetry], instance);

    var fetched = await _fetchAsync(conn, instance, unclaimed, hasTransport: false);
    var fetchedBehindRetry = await _fetchAsync(conn, instance, retried, hasTransport: false);

    await Assert.That(fetched).IsEquivalentTo([local1])
      .Because("a row with no destination is this instance's to deliver, so the stream still goes out only as a prefix");
    await Assert.That(fetchedBehindRetry).IsEmpty().Because("and its retry on the way still holds the rows behind it");
  }

  /// <summary>
  /// The fetch keeps the session's plan mode, so on a generic plan the parameter is not a constant. The gate is written
  /// in two forms for that: a caller with a transport runs the one that never reads a row's destination, and the form
  /// that does is not executed for it. A caller with none runs it, which is what makes this assertion able to fail.
  /// </summary>
  [Test]
  public async Task Fetch_ForAnInstanceWithATransport_OnAGenericPlan_NeverRunsTheGateThatReadsARowsDestinationAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = Guid.NewGuid();
    var first = await _insertAsync(conn, stream, null);
    _ = await _insertAsync(conn, stream, SENT);
    await _leaseAsync(conn, [first], instance);
    await _execAsync(conn, "SET plan_cache_mode = force_generic_plan");

    List<Guid> fetched = [];
    var withTransport = await ExecutedPlans.CaptureAsync(conn, async () => fetched = await _fetchAsync(conn, instance, stream, hasTransport: true));
    var withNone = await ExecutedPlans.CaptureAsync(conn, async () => _ = await _fetchAsync(conn, instance, stream, hasTransport: false));

    await Assert.That(fetched).IsEquivalentTo([first]);
    await Assert.That(_unguardedDestinationTests(withNone, executedOnly: true)).IsNotEmpty()
      .Because("the premise: a caller with no transport runs the gate that reads each row's destination");
    await Assert.That(_unguardedDestinationTests(withTransport, executedOnly: false)).IsNotEmpty()
      .Because("the premise: that gate is in the generic plan a caller with a transport runs too");
    await Assert.That(_unguardedDestinationTests(withTransport, executedOnly: true)).IsEmpty()
      .Because("a caller with a transport never runs it: its gate reads what it read before");
  }

  [Test]
  public async Task Continue_ForAnInstanceWithNoTransport_SkipsTheRowsThatNeedOne_UnleasedAndUncharged_AndForAnyOtherCallerLeasesThemAsync() {
    var transportless = Guid.CreateVersion7();
    var transported = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, transportless);
    await _registerAsync(conn, transported);
    var skipping = Guid.NewGuid();
    await _ledgerAsync(conn, skipping, transportless);
    var sent1 = await _insertAsync(conn, skipping, SENT);
    var local2 = await _insertAsync(conn, skipping, null);
    var sent3 = await _insertAsync(conn, skipping, SENT);
    var local4 = await _insertAsync(conn, skipping, null);
    var whole = Guid.NewGuid();
    await _ledgerAsync(conn, whole, transported);
    List<Guid> wholeRows = [await _insertAsync(conn, whole, SENT), await _insertAsync(conn, whole, null), await _insertAsync(conn, whole, SENT)];

    var withNone = await _continueAsync(conn, transportless, skipping, hasTransport: false);
    var withTransport = await _continueAsync(conn, transported, whole, hasTransport: null);

    await Assert.That(withNone).IsEquivalentTo([local2, local4], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the continuation's walk skips a row that needs a transport, as the claim's does, and goes on behind it");
    await Assert.That(await _stateAsync(conn, [sent1, sent3])).IsEquivalentTo([(sent1, (Guid?)null, 0), (sent3, (Guid?)null, 0)])
      .Because("a continuation leases and charges no row its instance cannot send");
    await Assert.That(withTransport).IsEquivalentTo(wholeRows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every other caller continues its stream whole, as before");
    await Assert.That((await _stateAsync(conn, wholeRows)).Select(r => (r.Holder, r.Attempts)))
      .IsEquivalentTo(Enumerable.Repeat(((Guid?)transported, 1), 3));
  }

  // --- helpers ---------------------------------------------------------------------------------------

  /// <summary>Every condition in the plans that names a row's destination.</summary>
  private static List<string> _destinationTests(List<JsonElement> plans) =>
    [.. _conditions(plans, executedOnly: false).Where(c => c.Contains("destination", StringComparison.Ordinal))];

  /// <summary>The conditions that test a row's destination whatever the caller said: the ones not guarded by the parameter.</summary>
  private static List<string> _unguardedDestinationTests(List<JsonElement> plans, bool executedOnly) =>
    [.. _conditions(plans, executedOnly).Where(c => c.Contains("destination", StringComparison.Ordinal) && !c.Contains("COALESCE", StringComparison.Ordinal))];

  private static IEnumerable<string> _conditions(List<JsonElement> plans, bool executedOnly) =>
    plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => !executedOnly || (n.TryGetProperty("Actual Loops", out var loops) && loops.GetDouble() > 0))
      .SelectMany(n => _planConditions.Where(name => n.TryGetProperty(name, out _)).Select(name => n.GetProperty(name).GetString() ?? ""));

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _registerAsync(NpgsqlConnection conn, Guid instanceId, string heartbeat = "NOW()") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, {heartbeat}, NOW())";
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _ledgerAsync(NpgsqlConnection conn, Guid stream, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 0, @inst, NOW() - INTERVAL '1 minute', NOW() + INTERVAL '5 minutes')";
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>One unowned outbox row, appended to its stream; returns its id.</summary>
  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid? stream, string? destination, int? partition = 0) {
    var id = Guid.CreateVersion7();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      VALUES (@id, @destination, 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, @partition)";
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(destination), NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)destination ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(partition), NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)partition ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _setAsync(NpgsqlConnection conn, Guid messageId, string assignments) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"UPDATE wh_outbox SET {assignments} WHERE message_id = @id";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _leaseAsync(NpgsqlConnection conn, IEnumerable<Guid> ids, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The trailing named argument: nothing for a caller built before the parameter.</summary>
  private static string _transportArgument(bool? hasTransport) => hasTransport switch {
    true => ", p_has_transport => TRUE",
    false => ", p_has_transport => FALSE",
    null => "",
  };

  /// <summary>The outbox acquisition, as a sole instance; the rows it leased.</summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance, bool? hasTransport) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"SELECT message_id FROM claim_orphaned_outbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, 10, 100{_transportArgument(hasTransport)})";
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  /// <summary>The whole claim; the outbox streams it hands the drain.</summary>
  private static async Task<List<Guid>> _claimWorkAsync(NpgsqlConnection conn, Guid instance, bool? hasTransport) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"SELECT work_stream_id FROM claim_work(
      @inst, 'test', 'test-host', 1, p_max_streams => 100, p_outbox_run_length => 10{_transportArgument(hasTransport)})
      WHERE source = 'outbox'";
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  private static async Task<List<Guid>> _fetchAsync(NpgsqlConnection conn, Guid instance, Guid stream, bool? hasTransport) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT message_id FROM fetch_outbox_batch_in_stream_order(@streams, @inst, 100{_transportArgument(hasTransport)})";
    cmd.Parameters.AddWithValue("streams", new[] { stream });
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  /// <summary>A continuation of one stream from before its first row.</summary>
  private static async Task<List<Guid>> _continueAsync(NpgsqlConnection conn, Guid instance, Guid stream, bool? hasTransport) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT message_id FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 10{_transportArgument(hasTransport)})";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("streams", new[] { stream });
    cmd.Parameters.AddWithValue("after", _fromTheStart);
    return await _readIdsAsync(cmd);
  }

  private static async Task<List<Guid>> _readIdsAsync(NpgsqlCommand cmd) {
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  /// <summary>Each row's holder and attempts, as the database has them.</summary>
  private static async Task<List<(Guid MessageId, Guid? Holder, int Attempts)>> _stateAsync(NpgsqlConnection conn, List<Guid> ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id, instance_id, attempts FROM wh_outbox WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var rows = new List<(Guid, Guid?, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), await reader.IsDBNullAsync(1) ? null : reader.GetGuid(1), reader.GetInt32(2)));
    }
    return rows;
  }
}
