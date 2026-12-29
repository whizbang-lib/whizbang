// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.Tests.Shared;

/// <summary>
/// The messaging data plane's scenarios (#3399), against a real database, through a work coordinator exactly as the
/// claim loop and the drain, flush and lease-renewal workers call it: claim, fetch, complete, report a failure, renew a
/// lease, commit a handler's result, move a message to the dead letters. Shared by the Dapper and EF Core test projects:
/// the Dapper project runs each on the Dapper coordinator, and the driver parity test runs each on both coordinators and
/// compares what they observed.
/// </summary>
/// <remarks>
/// <para>
/// Nothing waits on time. Where a running service would wait (a retry's backoff, a lease's expiry, a dead instance's
/// heartbeat going stale), the scenario moves the row's own timestamp on the database, which is the clock the claim
/// compares against.
/// </para>
/// <para>
/// Each scenario asserts what must hold and returns a transcript of what it observed, with every id replaced by a
/// label, so two drivers' runs can be compared line by line. A scenario reads only its own streams and deregisters its
/// instances when it is done, so two runs can share a database.
/// </para>
/// </remarks>
internal static class MessagingDataPlaneScenarios {
  private const string HOST = "plane-host";
  private const int PARTITIONS = 10000;
  private const int FAILED_BIT = (int)MessageProcessingStatus.Failed;

  /// <summary>A driver's data plane: two coordinators (two instances of one service), its dead-letter store, its database.</summary>
  /// <param name="Service">The service name the instances register under; distinct per run on a shared database.</param>
  /// <param name="First">The first instance's coordinator.</param>
  /// <param name="Second">The second instance's coordinator.</param>
  /// <param name="DeadLetters">The driver's dead-letter store.</param>
  /// <param name="ConnectionString">The database.</param>
  internal sealed record Plane(
    string Service, IWorkCoordinator First, IWorkCoordinator Second, IDeadLetterStore DeadLetters, string ConnectionString);

  /// <summary>Every scenario by name, for a test that runs them all.</summary>
  internal static readonly IReadOnlyDictionary<string, Func<Plane, Task<List<string>>>> All =
    new Dictionary<string, Func<Plane, Task<List<string>>>>(StringComparer.Ordinal) {
      [nameof(OutboxPublishSucceedsAsync)] = OutboxPublishSucceedsAsync,
      [nameof(OutboxPublishFailsThenRetriesAsync)] = OutboxPublishFailsThenRetriesAsync,
      [nameof(OutboxIsDeadLetteredAtTheAttemptCapAsync)] = OutboxIsDeadLetteredAtTheAttemptCapAsync,
      [nameof(InboxIsReceivedAndDispatchedAsync)] = InboxIsReceivedAndDispatchedAsync,
      [nameof(InboxReceptorFailsThenRetriesAsync)] = InboxReceptorFailsThenRetriesAsync,
      [nameof(ALeaseIsRenewedThenLostAsync)] = ALeaseIsRenewedThenLostAsync,
      [nameof(TwoInstancesClaimTheSameStreamsAsync)] = TwoInstancesClaimTheSameStreamsAsync,
    };

  /// <summary>
  /// Two messages on one stream are claimed as their stream, fetched in order, published and completed; the stream is
  /// then offered to no one.
  /// </summary>
  public static async Task<List<string>> OutboxPublishSucceedsAsync(Plane plane) {
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var instance = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var first = log.Name("m1", TrackedGuid.New());
    var second = log.Name("m2", TrackedGuid.New());
    await plane.First.StoreOutboxMessagesAsync([_outbox(first, stream), _outbox(second, stream)], PARTITIONS);

    var batch = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim", batch, stream);
    await Assert.That(batch.OutboxStreamIds).Contains(stream).Because("the claim names the stream it leased");
    await Assert.That(batch.OutboxWork).IsEmpty().Because("a claim returns identity only");

    var rows = await plane.First.FetchOutboxBatchAsync([stream], instance);
    log.Outbox("fetch", rows);
    await Assert.That(rows.Select(r => r.MessageId)).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the drain's fetch returns the stream's rows in the order they were emitted");
    await Assert.That(rows.Select(r => r.Attempts)).IsEquivalentTo([1, 1]).Because("the claim charged each row its first attempt");

    var completed = await plane.First.CompleteOutboxPublishedAsync([first, second], debugMode: false);
    log.Add($"completed={completed}");
    await Assert.That(completed).IsEqualTo(2);

    var after = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim after completion", after, stream);
    await Assert.That(after.OutboxStreamIds).DoesNotContain(stream).Because("a published stream has nothing left to offer");
    var pending = await _pendingOutboxAsync(conn, stream);
    log.Add($"pending={pending}");
    await Assert.That(pending).IsEqualTo(0);
    await _stopAsync(plane.First, instance);
    return log.Lines;
  }

  /// <summary>
  /// A publish that fails is reported; the row is released with its error and held back for its backoff, so the next claim
  /// does not offer it. When its time arrives the claim offers it again, with the attempt counted and the error the drain
  /// reads; it then publishes and completes.
  /// </summary>
  public static async Task<List<string>> OutboxPublishFailsThenRetriesAsync(Plane plane) {
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var instance = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var message = log.Name("m1", TrackedGuid.New());
    await plane.First.StoreOutboxMessagesAsync([_outbox(message, stream)], PARTITIONS);

    var batch = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim", batch, stream);
    var rows = await plane.First.FetchOutboxBatchAsync([stream], instance);
    log.Outbox("fetch", rows);
    await Assert.That(rows.Single().Error).IsNull().Because("a row that has not failed records no error");

    await plane.First.ReportFailuresAsync(WorkCategory.Outbox, [_failure(rows.Single().MessageId, rows.Single().Status, "the transport refused the publish")]);
    var failed = await _outboxStateAsync(conn, message);
    log.Add($"after failure: {failed}");
    await Assert.That(failed.Leased).IsFalse().Because("a failed row's lease is released");
    await Assert.That(failed.Due).IsFalse().Because("a failed row waits out its backoff");
    await Assert.That(failed.Status & FAILED_BIT).IsEqualTo(FAILED_BIT);

    var early = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim before the retry is due", early, stream);
    await Assert.That(early.OutboxStreamIds).DoesNotContain(stream).Because("a row is not offered before its retry is due");

    await _outboxTimeArrivesAsync(conn, message);
    var retry = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim once the retry is due", retry, stream);
    await Assert.That(retry.OutboxStreamIds).Contains(stream).Because("a due retry is offered again");
    var retried = await plane.First.FetchOutboxBatchAsync([stream], instance);
    log.Outbox("fetch for the retry", retried);
    await Assert.That(retried.Single().Attempts).IsEqualTo(2).Because("the retry is the row's second attempt");
    await Assert.That(retried.Single().Error).IsEqualTo("the transport refused the publish")
      .Because("the drain reads the error the last failure recorded");

    var completed = await plane.First.CompleteOutboxPublishedAsync([message], debugMode: false);
    log.Add($"completed={completed}");
    await Assert.That(completed).IsEqualTo(1);
    await Assert.That(await _pendingOutboxAsync(conn, stream)).IsEqualTo(0);
    await _stopAsync(plane.First, instance);
    return log.Lines;
  }

  /// <summary>
  /// A message that fails every publish is retried until its attempts pass the cap, then moved to the dead letters with
  /// the error its last failure recorded; it leaves the outbox and is offered to no one again.
  /// </summary>
  public static async Task<List<string>> OutboxIsDeadLetteredAtTheAttemptCapAsync(Plane plane) {
    const int cap = 2;
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var instance = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var message = log.Name("m1", TrackedGuid.New());
    await plane.First.StoreOutboxMessagesAsync([_outbox(message, stream)], PARTITIONS);

    Guid? deadLetter = null;
    // Bounded by the cap: each pass is one claim, one fetch and one reported failure, and the pass after the cap moves it.
    for (var pass = 1; pass <= cap + 1; pass++) {
      var batch = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
      await Assert.That(batch.OutboxStreamIds).Contains(stream).Because($"pass {pass}: a due row is offered");
      var row = (await plane.First.FetchOutboxBatchAsync([stream], instance)).Single();
      log.Add($"pass {pass}: attempts={row.Attempts} error={row.Error ?? "none"}");
      await Assert.That(row.Attempts).IsEqualTo(pass);
      if (row.Attempts > cap) {
        // What the outbox drain does before it publishes a row past its cap.
        deadLetter = await plane.DeadLetters.MoveAsync(
          TrackedGuid.New(), DeadLetterSourceTable.OUTBOX, row.MessageId, MessageFailureReason.MaxAttemptsExceeded, row.Error,
          instance, "generation-1");
        break;
      }
      await plane.First.ReportFailuresAsync(WorkCategory.Outbox, [_failure(row.MessageId, row.Status, $"publish {pass} failed")]);
      await _outboxTimeArrivesAsync(conn, message);
    }

    await Assert.That(deadLetter.HasValue).IsTrue().Because("a row past its attempt cap is moved to the dead letters");
    var stored = await conn.QuerySingleAsync<(string SourceTable, int FailureReason, string ErrorText)>(
      "SELECT source_table, failure_reason, error_text FROM wh_dead_letters WHERE dead_letter_id = @id", new { id = deadLetter!.Value });
    log.Add($"dead letter: source={stored.SourceTable} reason={(MessageFailureReason)stored.FailureReason} error={stored.ErrorText}");
    await Assert.That(stored).IsEqualTo((DeadLetterSourceTable.OUTBOX, (int)MessageFailureReason.MaxAttemptsExceeded, $"publish {cap} failed"));
    var left = await conn.ExecuteScalarAsync<int>("SELECT count(*)::int FROM wh_outbox WHERE message_id = @message", new { message });
    log.Add($"left in the outbox={left}");
    await Assert.That(left).IsEqualTo(0).Because("a dead-lettered row leaves the outbox");
    var after = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim after the move", after, stream);
    await Assert.That(after.OutboxStreamIds).DoesNotContain(stream);
    await _stopAsync(plane.First, instance);
    return log.Lines;
  }

  /// <summary>
  /// A received command is claimed as its stream, with the rows the claim acquired counted and folded; the drain's fetch
  /// returns it, the handler's commit completes it, and the stream is offered to no one again.
  /// </summary>
  public static async Task<List<string>> InboxIsReceivedAndDispatchedAsync(Plane plane) {
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var instance = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var message = log.Name("m1", TrackedGuid.New());
    await plane.First.StoreInboxMessagesAsync([_inbox(message, stream)], PARTITIONS);

    var batch = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim", batch, stream);
    await Assert.That(batch.InboxStreamIds).Contains(stream).Because("the claim names the stream it leased");
    await Assert.That(batch.InboxWork).IsEmpty().Because("a claim returns identity only");
    await Assert.That(batch.InboxRowsAcquired).IsEqualTo(1).Because("the claim says how many inbox rows it leased");
    await Assert.That(batch.InboxStreams.Single(f => f.StreamId == stream).PendingRows).IsEqualTo(1);

    var rows = await plane.First.FetchInboxBatchAsync([stream], instance);
    log.Inbox("fetch", rows);
    var row = rows.Single();
    await Assert.That(row.MessageId).IsEqualTo(message);
    await Assert.That(row.Attempts).IsEqualTo(1);

    await plane.First.CommitHandlerResultAsync(_commit(instance, plane.Service, row.MessageId, row.Status));
    var state = await _inboxStateAsync(conn, message);
    log.Add($"after the commit: {state}");
    await Assert.That(state.Pending).IsFalse().Because("a handled message is no longer pending");

    var after = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim after the commit", after, stream);
    await Assert.That(after.InboxStreamIds).DoesNotContain(stream).Because("a handled stream has nothing left to offer");
    await _stopAsync(plane.First, instance);
    return log.Lines;
  }

  /// <summary>
  /// A receptor that fails is reported; the message is released with its error and held back for its backoff. When its
  /// time arrives the claim offers it again with the attempt counted and the error recorded, and the second run commits.
  /// </summary>
  public static async Task<List<string>> InboxReceptorFailsThenRetriesAsync(Plane plane) {
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var instance = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var message = log.Name("m1", TrackedGuid.New());
    await plane.First.StoreInboxMessagesAsync([_inbox(message, stream)], PARTITIONS);

    var batch = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim", batch, stream);
    var row = (await plane.First.FetchInboxBatchAsync([stream], instance)).Single();
    log.Inbox("fetch", [row]);

    await plane.First.ReportFailuresAsync(WorkCategory.Inbox, [_failure(row.MessageId, row.Status, "the receptor threw")]);
    var failed = await _inboxStateAsync(conn, message);
    log.Add($"after failure: {failed}");
    await Assert.That(failed.Pending).IsTrue().Because("a failed message is still owed its handling");
    await Assert.That(failed.Leased).IsFalse().Because("a failed message's lease is released");
    await Assert.That(failed.Due).IsFalse().Because("a failed message waits out its backoff");
    await Assert.That(failed.Status & FAILED_BIT).IsEqualTo(FAILED_BIT);

    var early = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim before the retry is due", early, stream);
    await Assert.That(early.InboxStreamIds).DoesNotContain(stream).Because("a message is not offered before its retry is due");

    await _inboxTimeArrivesAsync(conn, message);
    var retry = await plane.First.ClaimWorkAsync(_claim(instance, plane.Service));
    log.Claim("claim once the retry is due", retry, stream);
    await Assert.That(retry.InboxStreamIds).Contains(stream).Because("a due retry is offered again");
    var retried = (await plane.First.FetchInboxBatchAsync([stream], instance)).Single();
    log.Inbox("fetch for the retry", [retried]);
    await Assert.That(retried.Attempts).IsEqualTo(2).Because("the retry is the message's second attempt");
    await Assert.That(retried.Error).IsEqualTo("the receptor threw").Because("the dispatch reads the error the last failure recorded");

    await plane.First.CommitHandlerResultAsync(_commit(instance, plane.Service, retried.MessageId, retried.Status));
    var state = await _inboxStateAsync(conn, message);
    log.Add($"after the commit: {state}");
    await Assert.That(state.Pending).IsFalse();
    await _stopAsync(plane.First, instance);
    return log.Lines;
  }

  /// <summary>
  /// The holder of a lease renews it and keeps it. When the holder stops beating and its lease lapses, another instance
  /// claims the stream; the first holder's next renewal is told the row is no longer its own, and the new holder fetches
  /// and completes it.
  /// </summary>
  public static async Task<List<string>> ALeaseIsRenewedThenLostAsync(Plane plane) {
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var holder = await _registerAsync(plane.First, plane.Service);
    var stream = log.Name("stream", TrackedGuid.New());
    var message = log.Name("m1", TrackedGuid.New());
    await plane.First.StoreOutboxMessagesAsync([_outbox(message, stream)], PARTITIONS);
    var batch = await plane.First.ClaimWorkAsync(_claim(holder, plane.Service));
    log.Claim("the holder's claim", batch, stream);
    await Assert.That(batch.OutboxStreamIds).Contains(stream);

    // The lease is about to lapse; the renewal extends it.
    await conn.ExecuteAsync("UPDATE wh_outbox SET lease_expiry = NOW() + INTERVAL '5 seconds' WHERE message_id = @message", new { message });
    var notHeld = await plane.First.RenewHeldLeasesAsync(WorkCategory.Outbox, holder, [message], leaseSeconds: 600);
    var renewed = await conn.ExecuteScalarAsync<bool>(
      "SELECT lease_expiry > NOW() + INTERVAL '5 minutes' FROM wh_outbox WHERE message_id = @message", new { message });
    log.Add($"renewal: not held={notHeld.Count} extended={renewed}");
    await Assert.That(notHeld).IsEmpty().Because("the holder's row is its own");
    await Assert.That(renewed).IsTrue().Because("a renewal extends the holder's lease");

    // The holder dies: its heartbeat goes stale and its lease lapses. Another instance of the service arrives.
    await conn.ExecuteAsync("""
      UPDATE wh_service_instances SET last_heartbeat_at = NOW() - INTERVAL '1 hour' WHERE instance_id = @holder;
      UPDATE wh_outbox SET lease_expiry = NOW() - INTERVAL '1 minute' WHERE message_id = @message;
      """, new { holder, message });
    var successor = await _registerAsync(plane.Second, plane.Service);
    var taken = await plane.Second.ClaimWorkAsync(_claim(successor, plane.Service));
    log.Claim("the successor's claim", taken, stream);
    await Assert.That(taken.OutboxStreamIds).Contains(stream).Because("a lapsed lease is claimed by a live instance");

    var lost = await plane.First.RenewHeldLeasesAsync(WorkCategory.Outbox, holder, [message], leaseSeconds: 600);
    log.Add($"the first holder's renewal: not held={lost.Count}");
    await Assert.That(lost).IsEquivalentTo([message]).Because("a renewal says which rows are no longer the caller's");
    var owner = await conn.ExecuteScalarAsync<Guid?>("SELECT instance_id FROM wh_outbox WHERE message_id = @message", new { message });
    await Assert.That(owner).IsEqualTo(successor).Because("a refused renewal leaves the row with its new holder");

    var rows = await plane.Second.FetchOutboxBatchAsync([stream], successor);
    log.Outbox("the successor's fetch", rows);
    await Assert.That(rows.Select(r => r.MessageId)).IsEquivalentTo([message]);
    var completed = await plane.Second.CompleteOutboxPublishedAsync([message], debugMode: false);
    log.Add($"completed={completed}");
    await Assert.That(completed).IsEqualTo(1);
    await _stopAsync(plane.First, holder);
    await _stopAsync(plane.Second, successor);
    return log.Lines;
  }

  /// <summary>
  /// Two live instances of one service claim at the same moment: every stream is leased to exactly one of them, neither
  /// can fetch the other's, and between them they publish every message once.
  /// </summary>
  public static async Task<List<string>> TwoInstancesClaimTheSameStreamsAsync(Plane plane) {
    const int streams = 12;
    var log = new Transcript();
    await using var conn = await _openAsync(plane.ConnectionString);
    var first = await _registerAsync(plane.First, plane.Service);
    var second = await _registerAsync(plane.Second, plane.Service);
    var work = Enumerable.Range(0, streams).Select(_ => (Stream: (Guid)TrackedGuid.New(), Message: (Guid)TrackedGuid.New())).ToArray();
    await plane.First.StoreOutboxMessagesAsync([.. work.Select(w => _outbox(w.Message, w.Stream))], PARTITIONS);
    var mine = work.Select(w => w.Stream).ToHashSet();

    // Both claims are sent together; each is one statement, and the store decides who leases what.
    var claims = await Task.WhenAll(
      plane.First.ClaimWorkAsync(_claim(first, plane.Service) with { AllowSteal = true }),
      plane.Second.ClaimWorkAsync(_claim(second, plane.Service) with { AllowSteal = true }));
    var firstStreams = claims[0].OutboxStreamIds.Where(mine.Contains).ToList();
    var secondStreams = claims[1].OutboxStreamIds.Where(mine.Contains).ToList();
    await Assert.That(firstStreams.Intersect(secondStreams)).IsEmpty().Because("a stream is leased to one instance at a time");

    // Whatever the first round left (a partition the other instance owns is not taken) is claimed in later rounds; the
    // bound is the stream count, as each round that leaves work leases at least one stream.
    for (var round = 0; round < streams && firstStreams.Count + secondStreams.Count < streams; round++) {
      firstStreams.AddRange((await plane.First.ClaimWorkAsync(_claim(first, plane.Service) with { AllowSteal = true })).OutboxStreamIds.Where(mine.Contains));
      secondStreams.AddRange((await plane.Second.ClaimWorkAsync(_claim(second, plane.Service) with { AllowSteal = true })).OutboxStreamIds.Where(mine.Contains));
      firstStreams = [.. firstStreams.Distinct()];
      secondStreams = [.. secondStreams.Distinct()];
    }
    log.Add($"leased between them={firstStreams.Count + secondStreams.Count} shared={firstStreams.Intersect(secondStreams).Count()}");
    await Assert.That(firstStreams.Intersect(secondStreams)).IsEmpty().Because("no stream is ever leased to both");
    await Assert.That(firstStreams.Concat(secondStreams).ToHashSet().SetEquals(mine)).IsTrue()
      .Because("between them the two instances lease every stream");

    var leases = (await conn.QueryAsync<(Guid Stream, Guid? Holder)>(
      "SELECT stream_id, instance_id FROM wh_outbox WHERE stream_id = ANY(@mine)", new { mine = mine.ToArray() })).ToList();
    await Assert.That(leases.TrueForAll(l => l.Holder == (firstStreams.Contains(l.Stream) ? first : second))).IsTrue()
      .Because("each row is held by the instance whose claim returned its stream");

    var crossed = await plane.Second.FetchOutboxBatchAsync(firstStreams, second);
    log.Add($"rows the second instance fetches from the first's streams={crossed.Count}");
    await Assert.That(crossed).IsEmpty().Because("an instance fetches only what it leases");

    var firstRows = await plane.First.FetchOutboxBatchAsync(firstStreams, first);
    var secondRows = await plane.Second.FetchOutboxBatchAsync(secondStreams, second);
    await Assert.That(firstRows.Count + secondRows.Count).IsEqualTo(streams).Because("every message is fetched by exactly one instance");
    var completed = await plane.First.CompleteOutboxPublishedAsync([.. firstRows.Select(r => r.MessageId)], debugMode: false)
      + await plane.Second.CompleteOutboxPublishedAsync([.. secondRows.Select(r => r.MessageId)], debugMode: false);
    log.Add($"completed={completed}");
    await Assert.That(completed).IsEqualTo(streams);
    var pending = await conn.ExecuteScalarAsync<int>(
      "SELECT count(*)::int FROM wh_outbox WHERE stream_id = ANY(@mine) AND processed_at IS NULL", new { mine = mine.ToArray() });
    await Assert.That(pending).IsEqualTo(0);
    await _stopAsync(plane.First, first);
    await _stopAsync(plane.Second, second);
    return log.Lines;
  }

  // ----- what a scenario builds and reads -----

  /// <summary>What a scenario observed, with ids replaced by labels so two runs compare line by line.</summary>
  private sealed class Transcript {
    private readonly Dictionary<Guid, string> _names = [];

    public List<string> Lines { get; } = [];

    public Guid Name(string label, Guid id) {
      _names[id] = label;
      return id;
    }

    public void Add(string line) => Lines.Add(line);

    /// <summary>A claim, as far as it concerns <paramref name="stream"/>: other tests' and other runs' streams are left out.</summary>
    public void Claim(string step, WorkBatch batch, Guid stream) {
      var fold = batch.InboxStreams.SingleOrDefault(f => f.StreamId == stream);
      Add($"{step}: outbox={batch.OutboxStreamIds.Contains(stream)} inbox={batch.InboxStreamIds.Contains(stream)} "
        + $"perspective={batch.PerspectiveStreamIds.Contains(stream)} bodies={batch.OutboxWork.Count + batch.InboxWork.Count + batch.PerspectiveWork.Count} "
        + $"fold={(fold is null ? "none" : $"{fold.FoldedPriority}/{fold.PendingRows}")} "
        + $"epoch={(batch.StreamEpochs.TryGetValue(stream, out var epoch) ? epoch.ToString(CultureInfo.InvariantCulture) : "none")} "
        + $"registrationStale={batch.InstanceRegistrationStale} assignmentStale={batch.PartitionAssignmentStale} mapUnavailable={batch.PartitionMapUnavailable}");
    }

    public void Outbox(string step, IReadOnlyList<OutboxBatchRow> rows) =>
      Add($"{step}: " + string.Join("; ", rows.Select(r =>
        $"{_names[r.MessageId]} stream={_names[r.StreamId!.Value]} attempts={r.Attempts} status={r.Status} destination={r.Destination} "
        + $"type={r.MessageType} event={r.IsEvent} priority={r.Priority} error={r.Error ?? "none"}")));

    public void Inbox(string step, IReadOnlyList<InboxBatchRow> rows) =>
      Add($"{step}: " + string.Join("; ", rows.Select(r =>
        $"{_names[r.MessageId]} stream={_names[r.StreamId!.Value]} attempts={r.Attempts} status={r.Status} handler={r.HandlerName} "
        + $"type={r.MessageType} event={r.IsEvent} priority={r.Priority} scheme={r.DerivationScheme} error={r.Error ?? "none"}")));
  }

  private static async Task<NpgsqlConnection> _openAsync(string connectionString) {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>A new instance of the service, registered by its first heartbeat as a host's is.</summary>
  private static async Task<Guid> _registerAsync(IWorkCoordinator coordinator, string service) {
    Guid instance = TrackedGuid.New();
    _ = await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(instance, service, HOST, 1));
    return instance;
  }

  /// <summary>
  /// The instance stops, as a host's graceful stop deregisters it: it no longer counts among the service's live
  /// instances, so a later run on the same database is not ranked against it.
  /// </summary>
  private static Task _stopAsync(IWorkCoordinator coordinator, Guid instance) => coordinator.DeregisterInstanceAsync(instance);

  private static ClaimWorkRequest _claim(Guid instance, string service) => new(
    InstanceId: instance,
    ServiceName: service,
    HostName: HOST,
    ProcessId: 1,
    PartitionCount: PARTITIONS,
    MaxAcquireRows: 100,
    MaxOutboxAcquireRows: 100,
    OutboxRunLength: 100);

  private static MessageEnvelope<JsonElement> _envelope(Guid messageId) => new() {
    MessageId = MessageId.From(messageId),
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    Hops = [],
    Payload = JsonElement.Parse("{}"),
  };

  private static OutboxMessage _outbox(Guid messageId, Guid stream) => new() {
    MessageId = messageId,
    Destination = "plane-topic",
    Envelope = _envelope(messageId),
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
    MessageType = "Plane.Message, Plane",
    StreamId = stream,
    IsEvent = false,
  };

  private static InboxMessage _inbox(Guid messageId, Guid stream) => new() {
    MessageId = messageId,
    HandlerName = "PlaneHandler",
    Envelope = _envelope(messageId),
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
    MessageType = "Plane.Command, Plane",
    StreamId = stream,
    IsEvent = false,
  };

  private static MessageFailure _failure(Guid messageId, int status, string error) => new() {
    MessageId = messageId,
    CompletedStatus = (MessageProcessingStatus)status,
    Error = error,
    Reason = MessageFailureReason.TransportException,
  };

  /// <summary>The commit a dispatch makes once the receptor has run.</summary>
  private static HandlerCommitRequest _commit(Guid instance, string service, Guid messageId, int status) => new(
    HandlerId: messageId,
    InstanceId: instance,
    ServiceName: service,
    HostName: HOST,
    ProcessId: 1,
    PartitionCount: PARTITIONS,
    InboxCompletion: new HandlerInboxCompletion(messageId, status | (int)MessageProcessingStatus.Published));

  private static Task<int> _pendingOutboxAsync(NpgsqlConnection conn, Guid stream) =>
    conn.ExecuteScalarAsync<int>(
      "SELECT count(*)::int FROM wh_outbox WHERE stream_id = @stream AND processed_at IS NULL", new { stream });

  /// <summary>A work row's state, as the claim judges it.</summary>
  private readonly record struct RowState(bool Pending, bool Leased, bool Due, int Status, int Attempts, string? Error);

  private const string STATE_COLUMNS =
    "processed_at IS NULL, instance_id IS NOT NULL, COALESCE(scheduled_for <= NOW(), TRUE), status, attempts, error";

  private static Task<RowState> _outboxStateAsync(NpgsqlConnection conn, Guid message) =>
    _stateAsync(conn, $"SELECT {STATE_COLUMNS} FROM wh_outbox WHERE message_id = @message", message);

  /// <summary>The inbox row's work state; a row whose handling removed it reads as not pending.</summary>
  private static Task<RowState> _inboxStateAsync(NpgsqlConnection conn, Guid message) =>
    _stateAsync(conn, $"SELECT {STATE_COLUMNS} FROM wh_inbox_state WHERE message_id = @message", message);

  private static async Task<RowState> _stateAsync(NpgsqlConnection conn, string sql, Guid message) {
    await using var read = conn.CreateCommand();
    read.CommandText = sql;
    read.Parameters.AddWithValue(nameof(message), message);
    await using var reader = await read.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return new RowState(Pending: false, Leased: false, Due: false, Status: 0, Attempts: 0, Error: null);
    }
    var error = await reader.IsDBNullAsync(5) ? null : reader.GetString(5);
    return new RowState(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt32(3), reader.GetInt32(4), error);
  }

  /// <summary>The retry's backoff has passed: the row is due on the database's clock, which the claim compares against.</summary>
  private static async Task _outboxTimeArrivesAsync(NpgsqlConnection conn, Guid message) =>
    _ = await conn.ExecuteAsync("UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @message", new { message });

  private static async Task _inboxTimeArrivesAsync(NpgsqlConnection conn, Guid message) =>
    _ = await conn.ExecuteAsync("UPDATE wh_inbox_state SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @message", new { message });
}
