// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;


/// <summary>
/// Dapper implementation of IWorkCoordinator for lease-based work coordination.
/// Each operation calls its own focused PostgreSQL function (claim_work, store_outbox_messages,
/// store_inbox_messages, commit_handler_result, flush_completions, record_heartbeat and others).
/// </summary>
/// <param name="connectionString">The database the coordinator works in.</param>
/// <param name="jsonOptions">Serializer options for the envelopes it stores and reads.</param>
/// <param name="logger">Optional logger.</param>
/// <param name="gate">Optional cap on concurrent coordinator calls.</param>
/// <param name="schema">
/// The schema every statement is qualified with. Null takes the first schema the connection string's <c>Search Path</c>
/// names, else asks the server (<c>current_schema()</c>) once and keeps the answer (#1508).
/// </param>
/// <docs>data/drivers</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorNamedSchemaTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "The schema prefix cannot be a bind parameter, so it is interpolated. It is built by PgIdentifier.Quote, which doubles any embedded quote, so it cannot terminate the identifier early. Every value is a bound parameter.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1845:Use span-based 'string.Concat'", Justification = "Debug logging with substring truncation - span-based operations not worth complexity for diagnostic output")]
#pragma warning disable S107 // Optional collaborators, each defaulted; DI supplies what is registered.
public partial class DapperWorkCoordinator(
  string connectionString,
  JsonSerializerOptions jsonOptions,
  ILogger<DapperWorkCoordinator>? logger = null,
  WorkCoordinatorGate? gate = null,
  string? schema = null,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null,
  Whizbang.Core.Observability.WorkCoordinatorMetrics? metrics = null,
  PartitionTenures? tenures = null,
  Whizbang.Core.Addressing.IntegrityCapabilityAnnouncement? integrity = null
) : IWorkCoordinator {
#pragma warning restore S107
  // #3087: this instance's integrity capability level, from the one source the addressed-delivery hello reads; every beat
  // says it.
  private readonly int _integrityLevel = Whizbang.Core.Addressing.IntegrityCapability.LevelOf(integrity);
  // #2556: the process's tenure ledger. Claims and fetches record into it; every write that commits a result names the
  // epoch its work was claimed under from it, so no worker has to carry the epoch.
  private readonly PartitionTenures? _tenures = tenures;

  private List<T> _recorded<T>(List<T> rows, Func<T, Guid> workId, Func<T, Guid?> streamId) {
    TenureFill.RecordFetched(_tenures, rows, workId, streamId);
    return rows;
  }

  // Perspective work also holds its stream's perspective writes until it ends (#2557).
  private List<T> _recordedPerspective<T>(List<T> rows, Func<T, Guid> workId, Func<T, Guid?> streamId) {
    TenureFill.RecordFetchedPerspective(_tenures, rows, workId, streamId);
    return rows;
  }

  // #2554, #2556: counts fenced writes and claims that found no valid partition map.
  private readonly Whizbang.Core.Observability.WorkCoordinatorMetrics? _metrics = metrics;
  // #2528: every outbox and inbox write checks its message ids before any SQL runs.
  private readonly Whizbang.Core.Validation.GuidOrderingValidator _guidOrdering =
    guidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default;
  private const string OUTBOX_ENTRY_POINT = "DapperWorkCoordinator.OutboxWrite";
  private const string INBOX_ENTRY_POINT = "DapperWorkCoordinator.InboxWrite";
  private readonly string _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
  private readonly JsonSerializerOptions _jsonOptions = jsonOptions ?? throw new ArgumentNullException(nameof(jsonOptions));

  /// <summary>Whether the store's serializer options write a strongly-typed id as its UUID string, asked once (#2518).</summary>
  private bool? _writesUuidStrings;
  private readonly ILogger<DapperWorkCoordinator>? _logger = logger;
  private readonly WorkCoordinatorGate? _gate = gate;
  // The schema every statement is qualified with (#1508): the one this coordinator was given, else the first the
  // connection string's Search Path names, else the server's answer on first use (see DapperCoordinatorSchema).
  private string? _schema = string.IsNullOrWhiteSpace(schema) ? DapperCoordinatorSchema.FromConnectionString(connectionString) : schema;

  /// <summary>
  /// The configured schema as a statement prefix (<c>"svc".</c>). Every statement is qualified with it, because a
  /// pooled connection does not carry a configured <c>search_path</c> to the server connection it lands on (#1508).
  /// </summary>
  private async ValueTask<string> _prefixAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken) {
    _schema ??= await DapperCoordinatorSchema.CurrentAsync(connection, cancellationToken).ConfigureAwait(false);
    return PgIdentifier.Quote(_schema) + ".";
  }

  /// <summary>
  /// Reports perspective cursor completion directly (out-of-band).
  /// Calls complete_perspective_cursor_work SQL function directly without full work batch processing.
  /// </summary>
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:Deregister_ThroughTheCoordinator_TheOwnerOfWhatItReleasedHearsItAsync</tests>
  public async Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2958: the release queues a doorbell for each live owner of what it released; rung after the call commits.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    // upstream-workaround: DapperLib/DapperAOT#251
    // #3136: a command of its own, not Dapper: the call is cancellable and its SQL carries the schema, which Dapper.AOT
    // cannot generate together.
    await using (var deregister = __scope.Connection.CreateCoordinatorCommand()) {
      deregister.CommandText = $"SELECT {prefix}deregister_instance(@instanceId)";
      deregister.Parameters.AddWithValue(nameof(instanceId), instanceId);
      await deregister.ExecuteNonQueryAsync(cancellationToken);
    }
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
  }

  /// <inheritdoc />
  public async ValueTask<OutstandingWork?> CountOutstandingWorkAsync(
      Guid instanceId, CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #3136: read into a named row, bound by column name: Dapper.AOT generates no reader for a tuple result, and a
    // tuple bound by position put counts in the wrong fields if the SELECT were ever reordered.
    var counts = await connection.QuerySingleAsync<OutstandingWorkRow>(
      $"SELECT inbox_rows AS InboxRows, outbox_rows AS OutboxRows, perspective_rows AS PerspectiveRows FROM {prefix}count_outstanding_work(@instanceId)",
      new { instanceId },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return new OutstandingWork {
      InboxRows = counts.InboxRows,
      OutboxRows = counts.OutboxRows,
      PerspectiveRows = counts.PerspectiveRows
    };
  }

  /// <inheritdoc />
  public async Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    return await connection.QuerySingleAsync<WorkCoordinatorStatistics>($@"
      SELECT
        (SELECT COUNT(*) FROM {prefix}wh_perspective_events WHERE processed_at IS NULL) as PendingPerspectiveEvents,
        (SELECT COUNT(*) FROM {prefix}wh_outbox WHERE processed_at IS NULL) as PendingOutbox,
        (SELECT COUNT(*) FROM {prefix}wh_inbox_state WHERE processed_at IS NULL) as PendingInbox,
        (SELECT COUNT(*) FROM {prefix}wh_active_streams) as ActiveStreams",
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <inheritdoc />
  public async Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(
    int partitionCount,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    return await PartitionRecompute.RunAsync(__scope.Connection, prefix + PartitionRecompute.FUNCTION_NAME, partitionCount, cancellationToken);
  }

  /// <summary>
  /// Stores inbox messages directly via the store_inbox_messages SQL function, which only inserts
  /// them with deduplication; nothing else runs in the same call.
  /// </summary>
  public async Task StoreInboxMessagesAsync(
    InboxMessage[] messages,
    int partitionCount,
    CancellationToken cancellationToken = default) {
    if (messages.Length == 0) {
      return;
    }

    var json = _serializeNewInboxMessages(messages);

    await PostgresDeadlockRetry.ExecuteAsync(async () => {
      await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
      var connection = __scope.Attributed;
      var prefix = await _prefixAsync(connection, cancellationToken);
      // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
      using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
      var now = DateTimeOffset.UtcNow;
      // #2832: a delivery whose derived id another emission holds is dead-lettered by the store and counted here.
      using (DerivedIdCollisionNotices.Watch(__scope.Connection, _metrics, _logger)) {
        await connection.ExecuteAsync(
          $"SELECT * FROM {prefix}store_inbox_messages(@messages::jsonb, NULL::uuid, NULL::timestamptz, @now, @partitionCount)",
          new {
            messages = json,
            now,
            partitionCount
          },
          commandTimeout: CoordinatorCommandTimeout.SECONDS);
      }
      // #720: ring the doorbells the store queued, after its commit.
      await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    }, logger: _logger, cancellationToken: cancellationToken);
  }

  /// <summary>
  /// Topology arc phase 8.5 — same store, plus the durable redelivery observations
  /// <c>store_inbox_messages</c> now returns for already-seen message ids. Reads the shared
  /// jsonb projection so Dapper and EF Core cannot drift on the shape poison detection depends on.
  /// </summary>
  public async Task<IReadOnlyList<Whizbang.Core.Messaging.InboxRedeliveryObservation>>
      StoreInboxMessagesWithObservationsAsync(
      InboxMessage[] messages,
      int partitionCount,
      CancellationToken cancellationToken = default) {
    if (messages.Length == 0) {
      return [];
    }

    var json = _serializeNewInboxMessages(messages);
    var observedIds = Array.ConvertAll(messages, static m => m.MessageId);
    string? projection = null;

    await PostgresDeadlockRetry.ExecuteAsync(async () => {
      await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
      var connection = __scope.Attributed;
      var prefix = await _prefixAsync(connection, cancellationToken);
      // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
      using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
      var now = DateTimeOffset.UtcNow;

      // The store runs exactly as StoreInboxMessagesAsync runs it — same function, same
      // parameters, result discarded. The observation read is a SECOND statement in the SAME
      // command, so the pair is one round trip and Postgres orders them for us.
      // #2832: a delivery whose derived id another emission holds is dead-lettered by the store and counted here.
      using (DerivedIdCollisionNotices.Watch(__scope.Connection, _metrics, _logger)) {
        await connection.ExecuteAsync(
          $"SELECT * FROM {prefix}store_inbox_messages(@messages::jsonb, NULL::uuid, NULL::timestamptz, @now, @partitionCount)",
          new { messages = json, now, partitionCount },
          commandTimeout: CoordinatorCommandTimeout.SECONDS);
      }
      projection = await connection.ExecuteScalarAsync<string?>(
        Whizbang.Data.Postgres.InboxRedeliveryObservationSql.ObservationQuery(prefix),
        new { observedIds },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
      // #720: ring the doorbells the store queued, after its commit.
      await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    }, logger: _logger, cancellationToken: cancellationToken);

    return Whizbang.Core.Messaging.InboxRedeliveryObservation.ParseProjection(projection);
  }

  /// <summary>
  /// #2958: the same store, counting the stored rows that are work the receiving instance could claim now
  /// (<see cref="Whizbang.Data.Postgres.InboxStoreWorkSql"/>), and reading the redelivery observations after it when asked,
  /// exactly as <see cref="StoreInboxMessagesWithObservationsAsync"/> reads them.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInboxStoreWorkForInstanceTests.cs</tests>
  public async Task<Whizbang.Core.Messaging.InboxStoreReport> StoreInboxMessagesForInstanceAsync(
      InboxMessage[] messages,
      int partitionCount,
      Guid instanceId,
      bool readObservations,
      CancellationToken cancellationToken = default) {
    if (messages.Length == 0) {
      return new Whizbang.Core.Messaging.InboxStoreReport([], 0);
    }

    var json = _serializeNewInboxMessages(messages);
    var observedIds = Array.ConvertAll(messages, static m => m.MessageId);
    var work = 0;
    string? projection = null;

    await PostgresDeadlockRetry.ExecuteAsync(async () => {
      await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
      var connection = __scope.Attributed;
      var prefix = await _prefixAsync(connection, cancellationToken);
      // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
      using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
      var now = DateTimeOffset.UtcNow;
      // #2832: a delivery whose derived id another emission holds is dead-lettered by the store and counted here.
      using (DerivedIdCollisionNotices.Watch(__scope.Connection, _metrics, _logger)) {
        work = await connection.ExecuteScalarAsync<int>(
          Whizbang.Data.Postgres.InboxStoreWorkSql.StoreCountingWork(prefix),
          new { messages = json, now, partitionCount, instanceId },
          commandTimeout: CoordinatorCommandTimeout.SECONDS);
      }
      if (readObservations) {
        projection = await connection.ExecuteScalarAsync<string?>(
          Whizbang.Data.Postgres.InboxRedeliveryObservationSql.ObservationQuery(prefix),
          new { observedIds },
          commandTimeout: CoordinatorCommandTimeout.SECONDS);
      }
      // #720: ring the doorbells the store queued, after its commit.
      await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    }, logger: _logger, cancellationToken: cancellationToken);

    return new Whizbang.Core.Messaging.InboxStoreReport(
      readObservations ? Whizbang.Core.Messaging.InboxRedeliveryObservation.ParseProjection(projection) : [], work);
  }

  public async Task StoreOutboxMessagesAsync(
    OutboxMessage[] messages,
    int partitionCount,
    CancellationToken cancellationToken = default) {
    if (messages.Length == 0) {
      return;
    }

    var json = _serializeNewOutboxMessages(messages);

    // #1546: a WHIZ133 refusal of an event this write's caller awaits reaches it as MixedStreamEventException, and
    // (#1733) an awaited event on a sealed stream as StreamSealedException, and (#1738) one on a stream archived whole as
    // StreamArchivedException, and (#2659) one whose stream moved since its handling read it as StreamVersionConflictException.
    await Whizbang.Data.Postgres.DerivedIdCollisionRefusal.RunAsync(() => Whizbang.Data.Postgres.StreamVersionConflictRefusal.RunAsync(() => Whizbang.Data.Postgres.StreamArchivedRefusal.RunAsync(() => Whizbang.Data.Postgres.StreamSealedRefusal.RunAsync(() => Whizbang.Data.Postgres.MixedStreamRefusal.RunAsync(() => PostgresDeadlockRetry.ExecuteAsync(async () => {
      await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
      var connection = __scope.Attributed;
      var prefix = await _prefixAsync(connection, cancellationToken);
      // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
      using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
      var now = DateTimeOffset.UtcNow;
      // #2832: every derived-id collision the store refuses, raised or dead-lettered, is counted from its notice.
      using (DerivedIdCollisionNotices.Watch(__scope.Connection, _metrics, _logger)) {
        await connection.ExecuteAsync(
          $"SELECT * FROM {prefix}store_outbox_messages(@messages::jsonb, NULL::uuid, NULL::timestamptz, @now, @partitionCount)",
          new {
            messages = json,
            now,
            partitionCount
          },
          commandTimeout: CoordinatorCommandTimeout.SECONDS);
      }
      // #720: ring the doorbells the store queued, after its commit.
      await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    }, logger: _logger, cancellationToken: cancellationToken))))));
  }

  /// <inheritdoc />
  /// <docs>extending/internals/outbox-batch-strategy#when-a-flush-fails</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperOutboxDeadLetterTests.cs:StoreOutboxDeadLetters_WritesARecoverableDeadLetterAndALogRowPerMessageAsync</tests>
  public async Task<bool> StoreOutboxDeadLettersAsync(
    OutboxMessage[] messages,
    OutboxDeadLetterRequest request,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(messages);
    ArgumentNullException.ThrowIfNull(request);
    if (messages.Length == 0) {
      return true;
    }

    await _storeUnstoredDeadLettersAsync(new UnstoredDeadLetters(
      _serializeNewOutboxMessages(messages), messages.Length, "wh_store_outbox_dead_letters",
      (int)request.FailureReason, request.ErrorText, request.Attempts, request.InstanceId, request.Generation), cancellationToken);
    return true;
  }

  /// <inheritdoc />
  /// <docs>extending/internals/inbox-batch-strategy#when-a-flush-fails</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInboxDeadLetterTests.cs:StoreInboxDeadLetters_WritesARecoverableDeadLetterAndALogRowPerMessageAsync</tests>
  public async Task<bool> StoreInboxDeadLettersAsync(
    InboxMessage[] messages,
    InboxDeadLetterRequest request,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(messages);
    ArgumentNullException.ThrowIfNull(request);
    if (messages.Length == 0) {
      return true;
    }

    await _storeUnstoredDeadLettersAsync(new UnstoredDeadLetters(
      _serializeNewInboxMessages(messages), messages.Length, "wh_store_inbox_dead_letters",
      (int)request.FailureReason, request.ErrorText, request.Attempts, request.InstanceId, request.Generation), cancellationToken);
    return true;
  }

  /// <summary>The arguments of <c>wh_store_outbox_dead_letters</c> (256) and <c>wh_store_inbox_dead_letters</c> (257).</summary>
  private sealed record UnstoredDeadLetters(
    string MessagesJson, int Count, string Function, int FailureReason, string? ErrorText, int Attempts, Guid InstanceId, string Generation);

  /// <summary>
  /// Writes messages a batcher accepted and never stored to the dead-letter table through the given function, one
  /// dead letter id per message (#1871, #1885).
  /// </summary>
  private async Task _storeUnstoredDeadLettersAsync(UnstoredDeadLetters call, CancellationToken cancellationToken) {
    var deadLetterIds = new Guid[call.Count];
    for (var i = 0; i < deadLetterIds.Length; i++) {
      deadLetterIds[i] = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    }
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    await connection.ExecuteScalarAsync<int>(
      $"SELECT {prefix}{call.Function}(@messages::jsonb, @deadLetterIds, @failureReason, @errorText, @attempts, @instanceId, @generation)",
      new {
        messages = call.MessagesJson,
        deadLetterIds,
        failureReason = call.FailureReason,
        errorText = call.ErrorText,
        attempts = call.Attempts,
        instanceId = call.InstanceId,
        generation = call.Generation
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <inheritdoc />
  public async Task<DateTimeOffset?> GetOldestSequenceHeldOutboxAsync(
    Guid instanceId,
    int maxRows,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var oldest = await connection.ExecuteScalarAsync(
      $"SELECT {prefix}wh_oldest_sequence_held_outbox(@instanceId, @maxRows)",
      new { instanceId, maxRows },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return Whizbang.Data.Postgres.ScalarResult.InstantOrNull(oldest);
  }

  /// <inheritdoc />
  public async Task<int> CleanupCompletedStreamsAsync(
    IReadOnlyList<Guid> streamIds,
    CancellationToken cancellationToken = default) {
    if (streamIds is null || streamIds.Count == 0) {
      return 0;
    }

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    return await connection.ExecuteScalarAsync<int>(
      $"SELECT {prefix}cleanup_completed_streams(@streamIds)",
      new { streamIds = streamIds.ToArray() },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  internal string SerializeFailures(MessageFailure[] failures) {
    if (failures.Length == 0) {
      return "[]";
    }

    var typeInfo = _jsonOptions.GetTypeInfo(typeof(MessageFailure[]));
    return JsonSerializer.Serialize(failures, typeInfo);
  }

  // Every outbox write funnels through here, so the time-ordering check refuses a non-v7 message id before any SQL
  // runs and nothing of the batch is written (#2528).
  private string _serializeNewOutboxMessages(OutboxMessage[] messages) {
    if (messages.Length == 0) {
      return "[]";
    }
    foreach (var message in messages) {
      _guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, OUTBOX_ENTRY_POINT);
    }

    var typeInfo = _jsonOptions.GetTypeInfo(typeof(OutboxMessage[]));
    return JsonSerializer.Serialize(messages, typeInfo);
  }

  // Every inbox write funnels through here, so the time-ordering check refuses a non-v7 message id before any SQL
  // runs and nothing of the batch is written (#2528).
  private string _serializeNewInboxMessages(InboxMessage[] messages) {
    if (messages.Length == 0) {
      return "[]";
    }
    foreach (var message in messages) {
      _guidOrdering.ValidateMessageId(message.MessageId, message.MessageType, INBOX_ENTRY_POINT);
      // A remote producer's stream id may reach this service only here (#2549): reported, or refused at Error before
      // any SQL runs, resolved through the message type's stored name. A composite's own row is not (#2898).
      _guidOrdering.ReportInboxStreamId(message, INBOX_ENTRY_POINT);
    }

    var typeInfo = _jsonOptions.GetTypeInfo(typeof(InboxMessage[]));
    return JsonSerializer.Serialize(messages, typeInfo);
  }

  private string _serializePerspectiveCompletions(PerspectiveCursorCompletion[] completions) {
    if (completions.Length == 0) {
      return "[]";
    }

    var typeInfo = _jsonOptions.GetTypeInfo(typeof(PerspectiveCursorCompletion[]));
    return JsonSerializer.Serialize(completions, typeInfo);
  }

  private void _logReportWithNoEventSkipped(Guid streamId, string perspectiveName, PerspectiveProcessingStatus status) {
    if (_logger is not null) {
      LogReportWithNoEventSkipped(_logger, streamId, perspectiveName, status);
    }
  }

  /// <summary>
  /// Reports a perspective cursor completion directly (out-of-band), through complete_perspective_cursor_work. A completion
  /// that names no event leaves the cursor as it is.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorDeepPathTests.cs:AReportThatNamesNoEvent_LeavesTheCursorAsItIsAsync</tests>
  public async Task ReportPerspectiveCompletionAsync(
    PerspectiveCursorCompletion completion,
    CancellationToken cancellationToken = default) {
    // #3478: a run that applied nothing names no event, so there is no position to record. Written, it took Completed and
    // the rewind flag off the cursor; the EF Core store skips it the same way.
    if (completion.LastEventId == Guid.Empty) {
      _logReportWithNoEventSkipped(completion.StreamId, completion.PerspectiveName, completion.Status);
      return;
    }

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var processedEventIdsJson = JsonSerializer.Serialize(
      completion.ProcessedEventIds,
      _jsonOptions.GetTypeInfo(typeof(Guid[])));

    await connection.ExecuteAsync(
      $"SELECT {prefix}complete_perspective_cursor_work(@StreamId, @PerspectiveName, @LastEventId, @ProcessedEventIds::jsonb, @Status, @Error, @ReplayedThrough::bigint, @Generation::bigint)",
      new {
        completion.StreamId,
        completion.PerspectiveName,
        completion.LastEventId,
        ProcessedEventIds = processedEventIdsJson,
        Status = (short)completion.Status,
        Error = (string?)null,
        // #2366: the replay frontier, stored on the cursor.
        ReplayedThrough = completion.ReplayedThroughCommitSequence,
        // #2788: the cursor generation the run read; a stale one leaves the cursor as it is.
        completion.Generation
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <summary>
  /// Reports perspective cursor failure directly (out-of-band).
  /// Calls complete_perspective_cursor_work SQL function directly without full work batch processing.
  /// </summary>
  public async Task ReportPerspectiveFailureAsync(
    PerspectiveCursorFailure failure,
    CancellationToken cancellationToken = default) {
    // #3478: a failure that names no event has no position to record it at; the EF Core store skips it the same way.
    if (failure.LastEventId == Guid.Empty) {
      _logReportWithNoEventSkipped(failure.StreamId, failure.PerspectiveName, failure.Status);
      return;
    }

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var processedEventIdsJson = JsonSerializer.Serialize(
      failure.ProcessedEventIds,
      _jsonOptions.GetTypeInfo(typeof(Guid[])));

    await connection.ExecuteAsync(
      $"SELECT {prefix}complete_perspective_cursor_work(@StreamId, @PerspectiveName, @LastEventId, @ProcessedEventIds::jsonb, @Status, @Error)",
      new {
        failure.StreamId,
        failure.PerspectiveName,
        failure.LastEventId,
        ProcessedEventIds = processedEventIdsJson,
        Status = (short)failure.Status,
        failure.Error
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <summary>
  /// Completes perspective events by deleting the specified work items from wh_perspective_events.
  /// Called per-stream immediately after processing (drain mode — no buffering).
  /// </summary>
  public async Task<int> CompletePerspectiveEventsAsync(
    Guid[] workItemIds,
    bool debugMode,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    return await connection.QuerySingleAsync<int>(
      $"SELECT {prefix}complete_perspective_events(@p_event_work_ids, @p_debug_mode)",
      new { p_event_work_ids = workItemIds, p_debug_mode = debugMode },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <summary>
  /// Batch-fetches events for multiple streams in a single call.
  /// Returns denormalized rows joining wh_perspective_events with wh_event_store.
  /// Only returns events leased to the requesting instance.
  /// </summary>
  public async Task<List<StreamEventData>> GetStreamEventsAsync(
    Guid instanceId,
    Guid[] streamIds,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var now = DateTimeOffset.UtcNow;
    var results = await connection.QueryAsync<StreamEventRow>(
      // 576 (#2551): the read that carries each event's version, its stream position; 902 (#2788): and each row's cursor
      // generation; 1052 (#2933): and each row's place against the cursor in its origin's order.
      $"SELECT * FROM {prefix}get_stream_events_with_origin_order(@p_instance_id, @p_stream_ids, @p_now)",
      new { p_instance_id = instanceId, p_stream_ids = streamIds, p_now = now },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    // #2591: a row without a body is named reaped (an ephemeral event) or missing (any other).
    var rows = await Whizbang.Data.Postgres.MissingEventBodySql.NameAsync(__scope.Connection, prefix, [.. results.Select(r => new StreamEventData {
      StreamId = r.out_stream_id,
      EventId = r.out_event_id,
      EventType = r.out_event_type,
      // #2591: a body that is gone reads as NULL; the row is named as unreadable rather than carrying a null body.
      EventData = r.out_event_data ?? string.Empty,
      UnreadableReason = r.out_event_data is null ? StreamEventData.BODY_MISSING : null,
      Metadata = r.out_metadata,
      Scope = r.out_scope,
      EventWorkId = r.out_event_work_id,
      Attempts = r.out_attempts,
      Failures = r.out_failures,
      Version = r.out_version,
      CursorGeneration = r.out_cursor_generation,
      FollowsCursorAt = r.out_follows_cursor_at,
    })], cancellationToken).ConfigureAwait(false);

    // #2556: each fetched piece of work is recorded under its stream's claimed tenure, which its result then names.
    return _recordedPerspective(rows, r => r.EventWorkId, r => r.StreamId);
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream = 100,
    CancellationToken cancellationToken = default)
    => FetchOutboxBatchAsync(streamIds, instanceId, maxPerStream, null, cancellationToken);

  /// <inheritdoc />
  public async Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streamIds);
    if (streamIds.Count == 0) {
      return [];
    }

    var streamArr = streamIds is Guid[] arr ? arr : [.. streamIds];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<OutboxBatchRowDto>(
      // 579 (#2551): the stream-ordered fetch, which ranks each stream by emission position and returns it.
      $"SELECT * FROM {prefix}fetch_outbox_batch_in_stream_order(@p_stream_ids, @p_instance_id, @p_max_per_stream, @p_max_bytes)",
      new { p_stream_ids = streamArr, p_instance_id = instanceId, p_max_per_stream = maxPerStream, p_max_bytes = maxBytes },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    // #2556: each fetched message is recorded under its stream's claimed tenure, which its result then names.
    return _recorded(rows.Select(_toOutboxBatchRow).ToList(), r => r.MessageId, r => r.StreamId);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<OutboxBatchRow>> ContinueOutboxStreamsAsync(
    IReadOnlyList<OutboxStreamCursor> streams,
    Guid instanceId,
    int runLength,
    long? maxBytes,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streams);
    if (streams.Count == 0) {
      return [];
    }

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    var rows = await __scope.Attributed.QueryAsync<OutboxBatchRowDto>(
      // 579 (#2551): the continuation in emission order, after the last position the drain published.
      $"SELECT * FROM {prefix}wh_continue_outbox_streams_in_emission_order(@p_instance_id, @p_stream_ids, @p_after_positions, @p_run_length, @p_max_bytes)",
      new {
        p_instance_id = instanceId,
        p_stream_ids = streams.Select(s => s.StreamId).ToArray(),
        p_after_positions = streams.Select(s => s.LastPublishedPosition).ToArray(),
        p_run_length = runLength,
        p_max_bytes = maxBytes
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    // Mapped exactly as fetch_outbox_batch_in_stream_order is, whose shape the continuation returns.
    // #2556: each fetched message is recorded under its stream's claimed tenure, which its result then names.
    return _recorded(rows.Select(_toOutboxBatchRow).ToList(), r => r.MessageId, r => r.StreamId);
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream = 100,
    CancellationToken cancellationToken = default)
    => FetchInboxBatchAsync(streamIds, instanceId, maxPerStream, null, cancellationToken);

  /// <inheritdoc />
  public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    CancellationToken cancellationToken = default)
    => _fetchInboxBatchAsync(streamIds, instanceId, maxPerStream, maxBytes, storePartitionCount: null, cancellationToken);

  /// <inheritdoc />
  /// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperDrainStoreTests.cs</tests>
  public Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchStoredAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    int partitionCount,
    CancellationToken cancellationToken = default)
    => _fetchInboxBatchAsync(streamIds, instanceId, maxPerStream, maxBytes, partitionCount, cancellationToken);

  // #2958: with a partition count, the drain's storing fetch (1142), which stores the streams' held, unstored events first.
  private async Task<IReadOnlyList<InboxBatchRow>> _fetchInboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    int? storePartitionCount,
    CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(streamIds);
    if (streamIds.Count == 0) {
      return [];
    }

    var streamArr = streamIds is Guid[] arr ? arr : [.. streamIds];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    using var steppedAside = Whizbang.Data.Postgres.InboxDrainStoreSql.Watch(__scope.Connection, _logger);
    var rows = await connection.QueryAsync<InboxBatchRowDto>(
      // 576 (#2551): the fetch that ranks each stream in stream order and returns the rank; 740 (#2633): and the
      // derivation scheme each row's first claim recorded.
      storePartitionCount is null
        ? $"SELECT * FROM {prefix}{Whizbang.Data.Postgres.InboxDerivationSchemeSql.FETCH_FUNCTION}(@p_stream_ids, @p_instance_id, @p_max_per_stream, @p_max_bytes)"
        : $"SELECT * FROM {prefix}{Whizbang.Data.Postgres.InboxDrainStoreSql.FETCH_FUNCTION}(@p_stream_ids, @p_instance_id, @p_max_per_stream, @p_max_bytes, @p_partition_count)",
      // NULL = count bound only, the pre-byte-budget behavior.
      new {
        p_stream_ids = streamArr,
        p_instance_id = instanceId,
        p_max_per_stream = maxPerStream,
        p_max_bytes = maxBytes,
        p_partition_count = storePartitionCount,
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    // #2556: each fetched message is recorded under its stream's claimed tenure, which its result then names.
    return _recorded(rows.Select(r => new InboxBatchRow {
      MessageId = r.message_id,
      StreamId = r.stream_id,
      HandlerName = r.handler_name,
      MessageType = r.message_type,
      EventData = r.event_data,
      Metadata = r.metadata,
      Scope = r.scope,
      Status = r.status,
      Attempts = r.attempts,
      PartitionNumber = r.partition_number,
      IsEvent = r.is_event,
      Error = r.error,
      Priority = r.priority,
      StreamPosition = r.stream_position,
      DerivationScheme = Whizbang.Data.Postgres.InboxDerivationSchemeSql.FromStored(r.derivation_scheme),
    }).ToList(), r => r.MessageId, r => r.StreamId);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<PendingPerspectiveEvent>> FetchPendingPerspectiveEventsAsync(
    Guid streamId,
    string perspectiveName,
    Guid instanceId,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(perspectiveName);

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<PendingPerspectiveEventDto>(
      $"SELECT * FROM {prefix}fetch_pending_perspective_events(@p_stream_id, @p_perspective_name, @p_instance_id)",
      new { p_stream_id = streamId, p_perspective_name = perspectiveName, p_instance_id = instanceId },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new PendingPerspectiveEvent(r.out_event_work_id, r.out_event_id, r.out_commit_sequence))];
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<PendingPerspectiveEvent>> ClaimAndFetchPendingPerspectiveEventsAsync(
    Guid streamId,
    string perspectiveName,
    Guid instanceId,
    TimeSpan leaseDuration,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(perspectiveName);

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var now = DateTime.UtcNow;
    var leaseExpiry = now + leaseDuration;

    var rows = await connection.QueryAsync<PendingPerspectiveEventDto>(
      $"SELECT * FROM {prefix}claim_and_fetch_pending_perspective_events(@p_stream_id, @p_perspective_name, @p_instance_id, @p_lease_expiry, @p_now)",
      new {
        p_stream_id = streamId,
        p_perspective_name = perspectiveName,
        p_instance_id = instanceId,
        p_lease_expiry = leaseExpiry,
        p_now = now,
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new PendingPerspectiveEvent(r.out_event_work_id, r.out_event_id, r.out_commit_sequence))];
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveSinkQueueTests.cs:FetchCollectiveSinkQueueAsync_ReturnsTheQueueInCommitOrderAsync</tests>
  public async Task<IReadOnlyList<CollectiveSinkQueueEntry>?> FetchCollectiveSinkQueueAsync(
    Guid streamId,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<PendingPerspectiveEventDto>(
      $"SELECT * FROM {prefix}wh_collective_sink_queue(@p_stream_id)",
      new { p_stream_id = streamId },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new CollectiveSinkQueueEntry(r.out_event_work_id, r.out_event_id, r.out_commit_sequence))];
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveSinkQueueTests.cs:FetchCollectiveSinkQueueHeadAsync_ReturnsTheHeadAndStopsAsync</tests>
  public async Task<IReadOnlyList<CollectiveSinkQueueEntry>?> FetchCollectiveSinkQueueHeadAsync(
    Guid streamId,
    IReadOnlyCollection<Guid> throughWorkIds,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var rows = await connection.QueryAsync<PendingPerspectiveEventDto>(
      "SELECT * FROM wh_collective_sink_queue_head(@p_stream_id, @p_through)",
      new { p_stream_id = streamId, p_through = throughWorkIds.ToArray() },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new CollectiveSinkQueueEntry(r.out_event_work_id, r.out_event_id, r.out_commit_sequence))];
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveSinkQueueTests.cs:FetchCollectiveSinkQueueMembersAsync_ReturnsTheNamedRowsStillQueuedAsync</tests>
  public async Task<IReadOnlyList<CollectiveSinkQueueEntry>> FetchCollectiveSinkQueueMembersAsync(
    Guid streamId,
    IReadOnlyCollection<Guid> workIds,
    IReadOnlyCollection<Guid> eventIds,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var rows = await connection.QueryAsync<PendingPerspectiveEventDto>(
      "SELECT * FROM wh_collective_sink_queue_members(@p_stream_id, @p_work_ids, @p_event_ids)",
      new { p_stream_id = streamId, p_work_ids = workIds.ToArray(), p_event_ids = eventIds.ToArray() },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new CollectiveSinkQueueEntry(r.out_event_work_id, r.out_event_id, r.out_commit_sequence))];
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<StreamEventData>> FetchEventsByIdsAsync(
    IReadOnlyList<Guid> eventIds,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(eventIds);
    if (eventIds.Count == 0) {
      return [];
    }

    var idArr = eventIds is Guid[] arr ? arr : [.. eventIds];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<EventBodyRowDto>(
      $"SELECT * FROM {prefix}fetch_events_by_ids(@p_event_ids)",
      new { p_event_ids = idArr },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    return [.. rows.Select(r => new StreamEventData {
      StreamId = r.out_stream_id,
      EventId = r.out_event_id,
      EventType = r.out_event_type,
      EventData = r.out_event_data,
      Metadata = r.out_metadata,
      Scope = r.out_scope,
      EventWorkId = Guid.Empty
    })];
  }

#pragma warning disable CA1707, IDE1006, S1144 // Dapper DTO with snake_case to match SQL function output columns.
  private static OutboxBatchRow _toOutboxBatchRow(OutboxBatchRowDto r) => new() {
    MessageId = r.message_id,
    StreamId = r.stream_id,
    Destination = r.destination,
    MessageType = r.message_type,
    EnvelopeType = r.envelope_type,
    EventData = r.event_data,
    Metadata = r.metadata,
    Scope = r.scope,
    Status = r.status,
    Attempts = r.attempts,
    PartitionNumber = r.partition_number,
    IsEvent = r.is_event,
    // #1627: the event-store columns the drain stamps the envelope's origin position from, and an order-critical
    // event's published predecessor (851). The first three were never mapped, so every event this driver drained went
    // out with no origin position.
    CommitSequence = r.commit_sequence,
    OriginServiceId = r.origin_service_id,
    OriginCommitSequence = r.origin_commit_sequence,
    PredecessorCommitSequence = r.predecessor_commit_sequence,
    PredecessorEventType = r.predecessor_event_type,
    // 912 (#2800): the version the event's origin appended it at.
    OriginStreamVersion = r.origin_stream_version,
    Error = r.error,
    Priority = r.priority,
    StreamPosition = r.stream_position,
  };

  // The rows the coordinator reads are internal, not private: Dapper.AOT generates their readers outside this class
  // (#3136).
  internal sealed class OutboxBatchRowDto {
    public Guid message_id { get; set; }
    public Guid? stream_id { get; set; }
    public string? destination { get; set; }
    public string message_type { get; set; } = string.Empty;
    public string? envelope_type { get; set; }
    public string event_data { get; set; } = string.Empty;
    public string metadata { get; set; } = string.Empty;
    public string? scope { get; set; }
    public int status { get; set; }
    public int attempts { get; set; }
    public int? partition_number { get; set; }
    public bool is_event { get; set; }
    // Slice 1 of release/v0.648.0-alpha.1 — see OutboxBatchRow.Error.
    public string? error { get; set; }
    // Priority step 1 (151): absent from a fetch_outbox_batch that predates 151, which Dapper leaves at zero.
    public int priority { get; set; }
    // 579 (#2551): the row's emission position, its place in its stream.
    public long stream_position { get; set; }
    public long? commit_sequence { get; set; }
    public Guid? origin_service_id { get; set; }
    public long? origin_commit_sequence { get; set; }
    // 851 (#1627): an order-critical event's published predecessor.
    public long? predecessor_commit_sequence { get; set; }
    public string? predecessor_event_type { get; set; }
    // 912 (#2800): the version the event's origin appended it at.
    public long? origin_stream_version { get; set; }
  }

  internal sealed class InboxBatchRowDto {
    public Guid message_id { get; set; }
    public Guid? stream_id { get; set; }
    public string handler_name { get; set; } = string.Empty;
    public string message_type { get; set; } = string.Empty;
    public string event_data { get; set; } = string.Empty;
    public string metadata { get; set; } = string.Empty;
    public string? scope { get; set; }
    public int status { get; set; }
    public int attempts { get; set; }
    public int? partition_number { get; set; }
    public bool is_event { get; set; }
    public string? error { get; set; }
    public int priority { get; set; }
    // 576 (#2551): the row's position in its stream.
    public long stream_position { get; set; }
    // 740 (#2633): the derivation scheme the row first ran under.
    public short derivation_scheme { get; set; }
  }

  internal sealed class PendingPerspectiveEventDto {
    public Guid out_event_work_id { get; set; }
    public Guid out_event_id { get; set; }
    // Dapper hydrates this from the LEFT-JOINed wh_event_store.commit_sequence column at
    // runtime via name-based mapping; Sonar's S3459 can't see that and flags it as
    // "unassigned auto-property". Suppressing the false positive here.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
      Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
    public long? out_commit_sequence { get; set; }
  }

  internal sealed class EventBodyRowDto {
    public Guid out_stream_id { get; set; }
    public Guid out_event_id { get; set; }
    public string out_event_type { get; set; } = string.Empty;
    public string out_event_data { get; set; } = string.Empty;
    public string? out_metadata { get; set; }
    public string? out_scope { get; set; }
  }
#pragma warning restore CA1707, IDE1006, S1144

  /// <summary>
  /// Gets the current checkpoint for a perspective stream.
  /// Returns null if no checkpoint exists yet.
  /// </summary>
  public async Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
    Guid streamId,
    string perspectiveName,
    CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var result = await connection.QueryFirstOrDefaultAsync<CursorQueryResult>(
      // #1734: the live cursor, else the one a whole-stream archive parked (a NewGeneration stream resumes after it).
      // #2366: and the frontier a completed replay read through, from the live cursor.
      // #2788: and the live cursor's generation, which the drain compares with the one each fetched row names.
      "SELECT c.stream_id, c.perspective_name, c.last_event_id, c.status, c.rewind_trigger_event_id, lc.replayed_through_commit_sequence, COALESCE(lc.generation, 0) AS generation, "
      // #2788: whether a rebuild of a strict perspective holds the cursor now (906).
      + "(lc.stream_lock_reason = 'rebuild' AND lc.stream_lock_expiry > now()) IS TRUE AS held_by_rebuild "
      + $"FROM {prefix}wh_perspective_resume_cursors(ARRAY[@StreamId]::uuid[], @PerspectiveName) c "
      + $"LEFT JOIN {prefix}wh_perspective_cursors lc ON lc.stream_id = c.stream_id AND lc.perspective_name = c.perspective_name",
      new { StreamId = streamId, PerspectiveName = perspectiveName },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);

    if (result == null) {
      return null;
    }

    return new PerspectiveCursorInfo {
      StreamId = result.stream_id,
      PerspectiveName = result.perspective_name,
      LastEventId = result.last_event_id,
      Status = (PerspectiveProcessingStatus)result.status,
      RewindTriggerEventId = result.rewind_trigger_event_id,
      ReplayedThroughCommitSequence = result.replayed_through_commit_sequence,
      Generation = result.generation,
      HeldByRebuild = result.held_by_rebuild
    };
  }

  /// <inheritdoc />
  /// <summary>
  /// Publishes debug retention and every configured retention window into <c>wh_settings</c> in one statement,
  /// where the maintenance sweep reads them. The same statement the EF Core coordinator runs.
  /// </summary>
  /// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperRetentionSettingsSyncTests.cs</tests>
  public async Task SyncRetentionSettingsAsync(
      IReadOnlyList<Whizbang.Core.Workers.RetentionSetting> settings, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(settings);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    await Whizbang.Data.Postgres.RetentionSettingsWriter.WriteAsync(__scope.Connection, prefix + "wh_settings", settings, cancellationToken)
      .ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:ReleaseLapsedLeases_ThroughTheCoordinator_ReleasesTheStray_AndTheOwnerHearsItAsync</tests>
  public async Task<int> ReleaseLapsedLeasesAsync(TimeSpan grace, CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    return await Whizbang.Data.Postgres.LapsedLeaseSweep.RunAsync(
      __scope.Connection, prefix + Whizbang.Data.Postgres.LapsedLeaseSweep.FUNCTION_NAME, prefix + DoorbellRinger.FUNCTION_NAME,
      prefix + IntakeRewrite.FUNCTION_NAME, grace,
      _logger, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <docs>fundamentals/events/archive-store#the-policy-per-stream-type</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveAppendPolicyTests.cs:SyncStreamTypePolicies_ThroughTheCoordinator_StoresTheConfiguredSetAsync</tests>
  public async Task SyncStreamTypePoliciesAsync(
      IReadOnlyList<Whizbang.Core.Archival.StreamTypePolicy> policies, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(policies);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    await Whizbang.Data.Postgres.StreamTypePolicyWriter.WriteAsync(
        __scope.Connection, prefix + Whizbang.Data.Postgres.StreamTypePolicyWriter.FUNCTION_NAME, policies, cancellationToken)
      .ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <summary>
  /// Publishes the host's debug-retention option into <c>wh_settings</c>. This engine used to inherit the no-op
  /// default, so debug retention marked rows the next sweep deleted.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperRetentionSettingsSyncTests.cs:TheOlderDebugOnlySync_NowWritesOnThisEngineAsync</tests>
  public Task SyncDebugRetentionSettingAsync(bool debugMode, CancellationToken cancellationToken = default)
    => SyncRetentionSettingsAsync([Whizbang.Core.Workers.RetentionSettingsBridge.DebugModeSetting(debugMode)], cancellationToken);

  /// <inheritdoc />
  /// <remarks>The unrestricted reap: <c>wh_perform_maintenance(NULL)</c>, which is what <c>perform_maintenance()</c> runs.</remarks>
  public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) =>
    PerformMaintenanceAsync(null, cancellationToken);

  /// <inheritdoc />
  public async Task<IReadOnlyList<string>> GetPendingInboxMessageTypesAsync(CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    await using var command = CoordinatorCommandTimeout.Apply(__scope.Connection.CreateWhizbangCommand());
    command.CommandText = Whizbang.Data.Postgres.PendingInboxTypesSql.Query(prefix);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var types = new List<string>();
    while (await reader.ReadAsync(cancellationToken)) {
      types.Add(reader.GetString(0));
    }
    return types;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<PurgedOrphanInboxRow>> PurgeOrphanInboxAsync(
      IReadOnlyList<string> handledTypeNames,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(handledTypeNames);

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    await using var command = CoordinatorCommandTimeout.Apply(__scope.Connection.CreateWhizbangCommand());
    command.CommandText = $"SELECT * FROM {prefix}purge_orphan_inbox(@handled_types)";
    var param = command.CreateParameter();
    param.ParameterName = "handled_types";
    param.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text;
    param.Value = handledTypeNames is string[] arr ? arr : [.. handledTypeNames];
    command.Parameters.Add(param);

    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var rows = new List<PurgedOrphanInboxRow>();
    while (await reader.ReadAsync(cancellationToken)) {
      rows.Add(new PurgedOrphanInboxRow(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2)
      ));
    }
    return rows;
  }

  /// <inheritdoc />
  public Task<long> DiscardPendingInboxMessagesAsync(
      IReadOnlyList<string> messageTypeNames,
      CancellationToken cancellationToken = default)
    => _discardPendingAsync(_discardPendingInboxSql, messageTypeNames, cancellationToken);

  /// <inheritdoc />
  public Task<long> DiscardPendingOutboxMessagesAsync(
      IReadOnlyList<string> messageTypeNames,
      CancellationToken cancellationToken = default)
    => _discardPendingAsync(_discardPendingOutboxSql, messageTypeNames, cancellationToken);

  /// <inheritdoc />
  public async Task<IReadOnlySet<Guid>?> GetStreamsWithPendingMessagesAsync(
      IReadOnlyList<Guid> streamIds,
      IReadOnlyList<string> messageTypeNames,
      CancellationToken cancellationToken = default) {
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    await _prefixAsync(__scope.Connection, cancellationToken);
    await using var command = CoordinatorCommandTimeout.Apply(__scope.Connection.CreateWhizbangCommand());
    return await Whizbang.Data.Postgres.StreamsWithPendingMessagesSql.ExecuteAsync(
      command, _schema!, streamIds, messageTypeNames, cancellationToken);
  }

  /// <inheritdoc />
  /// <remarks>
  /// State-based means the stream holds an event flagged <c>Ephemeral</c> (8) or <c>Compacted</c> (16): its log is
  /// not a source of truth, so the rebuild and rewind guards refuse it (#1538).
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStateBasedStreamsTests.cs</tests>
  public async Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(
      IReadOnlyList<Guid> streamIds,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streamIds);
    if (streamIds.Count == 0) {
      return [];
    }

    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    // upstream-workaround: DapperLib/DapperAOT#251
    // #3136: a command of its own, not Dapper: the call is cancellable and its SQL carries the schema, which Dapper.AOT
    // cannot generate together.
    await using var flagged = __scope.Connection.CreateCoordinatorCommand();
    flagged.CommandText = $"SELECT DISTINCT stream_id FROM {prefix}wh_event_store WHERE stream_id = ANY(@ids) AND (flags & 24) <> 0";
    flagged.Parameters.AddWithValue("ids", streamIds as Guid[] ?? [.. streamIds]);
    var rows = new List<Guid>();
    await using var reader = await flagged.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      rows.Add(reader.GetGuid(0));
    }
    return rows;
  }

  private const string TYPE_NAME_MATCH = "AND EXISTS (SELECT 1 FROM unnest(@type_names) AS t(name) WHERE strpos(r.message_type, t.name) > 0)";
  private const string DISCARD_PENDING_WHERE =
    "WHERE r.processed_at IS NULL AND r.instance_id IS NULL " + TYPE_NAME_MATCH;
  // 162: the inbox variant can no longer share DISCARD_PENDING_WHERE. message_type is a property
  // of the message and stays on wh_inbox; processed_at and instance_id are work state and moved,
  // so the predicate spans both tables. The DELETE stays on wh_inbox because that is the row being
  // removed, and its state row goes with it through ON DELETE CASCADE. USING keeps this one
  // statement so the caller's row count still measures it.
  private static string _discardPendingInboxSql(string prefix) =>
    $"DELETE FROM {prefix}wh_inbox r USING {prefix}wh_inbox_state s " +
    "WHERE s.message_id = r.message_id AND s.processed_at IS NULL AND s.instance_id IS NULL " + TYPE_NAME_MATCH;
  private static string _discardPendingOutboxSql(string prefix) => $"DELETE FROM {prefix}wh_outbox r " + DISCARD_PENDING_WHERE;

  // The payload builders below write JSON by hand, so they need the lower-case spellings:
  // StringBuilder.Append(bool) would emit "True"/"False", which no JSON reader accepts.
  private const string JSON_TRUE = "true";
  private const string JSON_FALSE = "false";

  /// <summary>
  /// The maintenance sweep behind "a feature that is off leaves nothing behind", for one table.
  /// Containment, not equality: a stored message_type may carry assembly version metadata or an envelope
  /// wrapper around the normalized name. Unleased only: a leased row is mid-flight and its own seam
  /// (the dispatch worker for the inbox, the publisher for the outbox) applies the same mode check.
  /// </summary>
  private async Task<long> _discardPendingAsync(
      Func<string, string> sql, IReadOnlyList<string> messageTypeNames, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(messageTypeNames);
    if (messageTypeNames.Count == 0) {
      return 0;
    }
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    await using var command = CoordinatorCommandTimeout.Apply(__scope.Connection.CreateWhizbangCommand());
    command.CommandText = sql(prefix);
    var param = Whizbang.Data.Postgres.PostgresArrayHelper.ToVarcharArray([.. messageTypeNames]);
    param.ParameterName = "type_names";
    command.Parameters.Add(param);
    return await command.ExecuteNonQueryAsync(cancellationToken);
  }

  #region LoggerMessage Declarations

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Serializing outbox message: MessageId={MessageId}, Destination={Destination}, EnvelopeType={EnvelopeType}, HopsCount={HopsCount}"
  )]
  static partial void LogSerializingOutboxMessage(ILogger logger, Guid messageId, string? destination, string envelopeType, int hopsCount);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Deserialized envelope: MessageId={MessageId}, Hops={HopsCount}"
  )]
  static partial void LogDeserializedEnvelope(ILogger logger, Guid messageId, int hopsCount);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "The report of {PerspectiveName} on stream {StreamId} (status {Status}) names no event, so its cursor is left as it is (#3478)"
  )]
  static partial void LogReportWithNoEventSkipped(ILogger logger, Guid streamId, string perspectiveName, PerspectiveProcessingStatus status);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "PostgreSQL Notice [{Severity}]: {Message}"
  )]
  static partial void LogPostgresNotice(ILogger logger, string severity, string message);

  [LoggerMessage(
    Level = LogLevel.Debug,
    Message = "Startup beat of instance {InstanceId} skipped: wh_record_startup_heartbeat does not exist yet. This driver creates it in its migration pass and registers the instance after it, so there is no row to keep alive until then."
  )]
  static partial void LogStartupBeatBeforeItsFunction(ILogger logger, Guid instanceId);

  // Every log method of this class is declared in this file, never beside its caller in another part: the net10.0
  // logging generator orders two declarations of one class differently from build to build (#2484).

  // Used by DapperWorkCoordinator.TableMaintenance.cs.
  [LoggerMessage(Level = LogLevel.Warning, Message = "Table {Table} was not rewritten: {Reason}")]
  static partial void LogTableNotRewritten(ILogger logger, string table, string reason);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Index {Index} was not {Action}: {Reason}")]
  static partial void LogQueueIndexNotTouched(ILogger logger, string index, string action, string reason);

  // Used by DapperWorkCoordinator.FleetAndCatalog.cs.
  [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to deserialize orphaned event {EventId} (type: {EventType}) for reconciliation")]
  static partial void LogOrphanedLifecycleEventUnreadable(ILogger logger, Exception ex, Guid eventId, string eventType);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Failed to parse reconciliation scope JSON; the replayed lifecycle event will run without its stored scope.")]
  static partial void LogReconcileScopeUnreadable(ILogger logger, Exception ex);

  // Used by DapperWorkCoordinator.RowRetention.cs.
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Row-retention declaration for {ClrTypeName} matched no wh_perspective_registry row: the perspective is NOT enrolled. "
            + "The registry key is the CLR type name (Outer+Model for a nested model); a row keyed in another form is a key drift"
  )]
  static partial void LogRetentionDeclarationMatchedNoRegistryRow(ILogger logger, string clrTypeName);

  #endregion

  #region Phase B: focused IWorkCoordinator methods

  /// <inheritdoc />
  public async Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    // #2323: the metadata with this build's stored form level, which the trim gate counts. #2518: the Dapper store writes
    // a strongly-typed id in whatever form its serializer options give it, whatever the gate says, so the heartbeat says
    // that form from its first beat: the UUID string with Whizbang's converters, the object form with an application's
    // own options that lack them.
    _writesUuidStrings ??= Whizbang.Core.Perspectives.WhizbangIdDocumentForm.WritesUuidStringWith(_jsonOptions);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2631: with the largest shared vector field state number this instance read here, which the drop gate counts.
    var store = Whizbang.Core.Perspectives.SharedVectorFields.Store(__scope.Connection.Database, _schema);
    var metadataJson = request.MetadataJson(
      Whizbang.Core.Perspectives.SharedVectorFields.ObservedSequence(store), _writesUuidStrings.Value, _integrityLevel);
    // record_heartbeat returns BOOLEAN (migration 106): false means this instance_id has been
    // tombstoned in wh_instance_evictions and the caller must stop heartbeating.
    // Migration 147: phase, version and the writer's stale threshold ride along; nulls keep the
    // SQL defaults.
    var alive = await connection.ExecuteScalarAsync<bool>(
      $"SELECT {prefix}record_heartbeat(@InstanceId, @ServiceName, @HostName, @ProcessId, @Metadata::jsonb, @LifecyclePhase, @LibraryVersion, @StaleThresholdSeconds, @ConnectionMode, @ApplicationVersion)",
      new {
        request.InstanceId,
        request.ServiceName,
        request.HostName,
        request.ProcessId,
        Metadata = metadataJson,
        request.LifecyclePhase,
        request.LibraryVersion,
        request.StaleThresholdSeconds,
        // 203 (#1254): how this instance reaches the database; null keeps the recorded mode.
        ConnectionMode = request.ConnectionMode is { } mode ? Whizbang.Core.Workers.InstanceConnectionModes.ToDatabaseValue(mode) : null,
        // 316 (#2027): the application version, recorded at registration like the library version.
        request.ApplicationVersion
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    // #2631: what this instance reads of the shared vector fields' states, which the next beat reports.
    await using (var states = connection.CreateWhizbangCommand()) {
      states.CommandTimeout = CoordinatorCommandTimeout.SECONDS;
      await Whizbang.Data.Postgres.SharedVectorFieldStates.RefreshAsync(states, prefix, store, _logger, cancellationToken).ConfigureAwait(false);
    }
    return alive;
  }

  /// <inheritdoc />
  /// <remarks>
  /// #2126: through <c>wh_record_startup_heartbeat</c>. This driver applies no bootstrap closure and registers the
  /// instance at the end of its pass, so on a database the pass has not reached yet (fresh, or an earlier release's) the
  /// function does not exist and there is no row of this instance to keep: the beat is accepted and writes nothing,
  /// rather than failing on every tick of the migration. Any other failure surfaces, for the heartbeat to log and retry.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStartupHeartbeatTests.cs</tests>
  public async Task<bool> RecordStartupHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    // Not behind the work gate: a starting instance's liveness must not queue behind the startup work it reports on.
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    try {
      return await Whizbang.Data.Postgres.StartupHeartbeatSql.RecordAsync(
        __scope.Connection, prefix + Whizbang.Data.Postgres.StartupHeartbeatSql.FUNCTION_NAME, request, cancellationToken)
        .ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedFunction) {
      if (_logger is { } log) {
        LogStartupBeatBeforeItsFunction(log, request.InstanceId);
      }
      return true;
    }
  }

  /// <inheritdoc />
  /// <remarks>
  /// #2126: through <c>wh_record_instance_exit</c>. This driver applies no bootstrap closure, so on a database its pass
  /// has not reached yet the function does not exist: the exit is then not recorded, and the answer says why, for the
  /// exit's log entry to state.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInstanceExitTests.cs</tests>
  public async Task<Whizbang.Core.RunControl.InstanceExitRecordResult> RecordInstanceExitAsync(
      Whizbang.Core.RunControl.InstanceExitRecord exitRecord, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(exitRecord);
    // Not behind the work gate: an exit must not queue behind the work it is leaving.
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    try {
      return await Whizbang.Data.Postgres.InstanceExitSql.RecordAsync(
        __scope.Connection, prefix + Whizbang.Data.Postgres.InstanceExitSql.FUNCTION_NAME, exitRecord, cancellationToken)
        .ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedFunction) {
      return Whizbang.Core.RunControl.InstanceExitRecordResult.NotWritten(
        "the exit record does not exist on this database yet: the schema pass has not created wh_record_instance_exit");
    }
  }

  /// <inheritdoc />
  /// <remarks>This driver keeps instance rows, so a stage counts as recorded only once its write lands (#1636).</remarks>
  public bool RecordsInstanceTransitions => true;

  /// <inheritdoc />
  public bool ReadsCursorsInBatches => true;

  /// <inheritdoc />
  public async Task<bool> RecordInstanceTransitionAsync(
      Whizbang.Core.Startup.InstanceTransition transition, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(transition);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // 278 (#1636): one write per transition, stage, phase and version together, and the only write of the phase. A null
    // stage is a phase-only write that keeps the stage; a null version keeps the recorded one.
    return await connection.ExecuteScalarAsync<bool>(
      $"SELECT {prefix}wh_record_instance_transition(@InstanceId, @Stage::smallint, @Message::text, @Phase, @LibraryVersion::text)",
      new {
        transition.InstanceId,
        Stage = transition.Stage is { } stage ? (short?)stage : null,
        transition.Message,
        Phase = transition.Phase.ToString(),
        transition.LibraryVersion,
      },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
  }

  /// <inheritdoc />
  public async Task<int> NotifyScheduledRetryDueAsync(CancellationToken cancellationToken = default) {
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var due = await connection.ExecuteScalarAsync<int>(
      $"SELECT COALESCE(SUM(stream_count), 0)::int FROM {prefix}notify_scheduled_retry_due()",
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    if (due > 0) {
      // #720: the probe queued a doorbell per due stream; ring them after its commit.
      await Whizbang.Data.Postgres.DoorbellRinger.RingAsync(__scope.Connection, prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    }
    return due;
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<PartitionHandover>> GetPartitionsHandingOverAsync(
    Guid instanceId, CancellationToken cancellationToken = default) {
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<HandoverRow>(
      $"SELECT partition_number AS Partition, epoch AS Epoch, next_owner_instance_id AS NextOwner FROM {prefix}wh_partitions_handing_over(@Id)",
      new { Id = instanceId }, commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return [.. rows.Select(r => new PartitionHandover(r.Partition, r.Epoch, r.NextOwner))];
  }

  /// <inheritdoc />
  public async Task<PartitionLeaveStatus> GetLeaveStatusAsync(Guid instanceId, CancellationToken cancellationToken = default) {
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var row = await connection.QuerySingleAsync<LeaveRow>(
      PartitionLeaveSql.Status(prefix, "@Id"),
      new { Id = instanceId }, commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return new PartitionLeaveStatus(row.Owned, row.OtherLiveCandidates);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:AcknowledgeHandover_ThroughTheCoordinator_TheNewOwnerHearsItAsync</tests>
  public async Task<IReadOnlyList<int>> AcknowledgeHandoverAsync(
    Guid instanceId, IReadOnlyList<PartitionHandover> handovers, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(handovers);
    if (handovers.Count == 0) {
      return [];
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2958: the flip queues a doorbell for the new owner of each partition it flipped; rung after the call commits.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    IReadOnlyList<int> flipped = [.. await connection.QueryAsync<int>(
      $"SELECT partition_number FROM {prefix}wh_acknowledge_handover(@Id, @Partitions, @Epochs)",
      new { Id = instanceId, Partitions = handovers.Select(h => h.Partition).ToArray(), Epochs = handovers.Select(h => h.Epoch).ToArray() },
      commandTimeout: CoordinatorCommandTimeout.SECONDS)];
    if (flipped.Count > 0) {
      // #3004: the rest of a large flip's rewrite, before the new owners are rung.
      _ = await IntakeRewrite.FinishAsync(__scope.Connection, prefix + IntakeRewrite.FUNCTION_NAME, _logger, cancellationToken);
    }
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    return flipped;
  }

  /// <inheritdoc />
  public Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, bool debugMode, CancellationToken cancellationToken = default) =>
    CompleteOutboxPublishedAsync(ids, epochs: null, debugMode, cancellationToken);

  /// <inheritdoc />
  public Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs, bool debugMode, CancellationToken cancellationToken = default) =>
    CompleteOutboxPublishedAsync(ids, epochs, sentWithoutPosition: null, debugMode, cancellationToken);

  /// <inheritdoc />
  public async Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids, IReadOnlyList<long?>? epochs, IReadOnlyList<Guid>? sentWithoutPosition, bool debugMode,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(ids);
    if (ids.Count == 0) {
      return 0;
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    var idArray = ids is Guid[] arr ? arr : [.. ids];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // 570 (#2556): the epoch each id was claimed under; a completion under one that moved on is fenced and reported.
    Guid[] sent = [.. sentWithoutPosition ?? []];
    int affected;
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(CompleteOutboxPublishedAsync))) {
      affected = await connection.ExecuteScalarAsync<int>(
        // complete_outbox_published keeps its two parameters; the fenced mark is its own function.
        // 909 (#2825): the events that left without their commit sequence, recorded by the same statement.
        $"SELECT {prefix}wh_complete_outbox_published_as_sent(@Ids, @DebugMode, @Epochs, @SentWithoutPosition)",
        new { Ids = idArray, DebugMode = debugMode, Epochs = _epochs(TenureFill.Epochs(_tenures, ids, epochs)), SentWithoutPosition = sent },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    TenureFill.Forget(_tenures, ids);
    return affected;
  }

  /// <inheritdoc />
  public Task CompletePerspectiveAsync(
    IReadOnlyList<PerspectiveCursorCompletion> cursors,
    IReadOnlyList<Guid> eventWorkIds,
    bool debugMode,
    CancellationToken cancellationToken = default) =>
    CompletePerspectiveAsync(cursors, eventWorkIds, eventWorkEpochs: null, debugMode, cancellationToken);

  /// <inheritdoc />
  public async Task CompletePerspectiveAsync(
    IReadOnlyList<PerspectiveCursorCompletion> cursors,
    IReadOnlyList<Guid> eventWorkIds,
    IReadOnlyList<long?>? eventWorkEpochs,
    bool debugMode,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(cursors);
    ArgumentNullException.ThrowIfNull(eventWorkIds);
    if (cursors.Count == 0 && eventWorkIds.Count == 0) {
      return;
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    // No caller-side emptiness test: the serializer already answers "[]" for an empty batch, and
    // duplicating that here left its own guard with no way to be reached (same shape as
    // SerializeFailures, which callers hand the array unconditionally).
    // #2556: each cursor and work id names the epoch its work was claimed under.
    var cursorsJson = _serializePerspectiveCompletions([.. TenureFill.Cursors(_tenures, cursors)]);
    var idArray = eventWorkIds is Guid[] earr ? earr : [.. eventWorkIds];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(CompletePerspectiveAsync))) {
      await connection.ExecuteAsync(
        $"SELECT {prefix}complete_perspective(@Cursors::jsonb, @Ids, @DebugMode, @Epochs)",
        new { Cursors = cursorsJson, Ids = idArray, DebugMode = debugMode, Epochs = _epochs(TenureFill.Epochs(_tenures, eventWorkIds, eventWorkEpochs)) },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    TenureFill.Forget(_tenures, eventWorkIds);
    // #720: ring the doorbells the completion queued, after its commit.
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
  }

  /// <inheritdoc />
  public async Task ReportFailuresAsync(
    WorkCategory category,
    IReadOnlyList<MessageFailure> failures,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(failures);
    if (failures.Count == 0) {
      return;
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    // #2556: each failure names its work's claimed epoch, and the fenced report (572) leaves out a stale one.
    var failuresJson = SerializeFailures([.. TenureFill.Failures(_tenures, failures)]);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(ReportFailuresAsync))) {
      await connection.ExecuteAsync(
        $"SELECT {prefix}wh_report_failures_fenced(@Category, @Failures::jsonb)",
        new { Category = category.ToSqlCategory(), Failures = failuresJson },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    // Failed work is no longer in hand; perspective work no longer holds its stream's writes (#2557).
    TenureFill.Forget(_tenures, failures.Select(f => f.MessageId));
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperWorkCoordinatorBroadTests.cs:RenewHeldLeasesAsync_ARowAnotherInstanceHolds_IsReportedAndLeftAloneAsync</tests>
  public async Task<IReadOnlyList<Guid>> RenewHeldLeasesAsync(
    WorkCategory category,
    Guid instanceId,
    IReadOnlyList<Guid> ids,
    int leaseSeconds = 300,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(ids);
    if (ids.Count == 0) {
      return [];
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    var idArray = ids is Guid[] arr ? arr : [.. ids];
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    // #3136: a command of its own, not Dapper: Dapper.AOT generates no call for an array result.
    await using var renew = __scope.Connection.CreateCoordinatorCommand();
    renew.CommandText = $"SELECT {prefix}wh_renew_held_leases(@Category, @InstanceId, @Ids, @LeaseSeconds)";
    renew.Parameters.AddWithValue("Category", category.ToSqlCategory());
    renew.Parameters.AddWithValue("InstanceId", instanceId);
    renew.Parameters.AddWithValue("Ids", idArray);
    renew.Parameters.AddWithValue("LeaseSeconds", leaseSeconds);
    // The function returns an empty array, never NULL, so the result is always a uuid[].
    return (Guid[])(await renew.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <inheritdoc />
  public async Task CommitHandlerResultAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    var payload = _buildHandlerCommitPayload(request);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(CommitHandlerResultAsync))) {
      await connection.ExecuteAsync(
        $"SELECT {prefix}commit_handler_result(@Payload::jsonb)", new { Payload = payload },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    // #720: ring the doorbells the commit queued, after the commit.
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<HandlerBatchResult>> CommitHandlerBatchAsync(
    IReadOnlyList<HandlerCommitRequest> requests, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(requests);
    if (requests.Count == 0) {
      return [];
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    var sb = new System.Text.StringBuilder("[");
    for (var i = 0; i < requests.Count; i++) {
      if (i > 0) {
        sb.Append(',');
      }
      sb.Append(_buildHandlerCommitPayload(requests[i]));
    }
    sb.Append(']');
    var batchJson = sb.ToString();
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    IEnumerable<HandlerBatchRow> rows;
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(CommitHandlerBatchAsync))) {
      rows = await connection.QueryAsync<HandlerBatchRow>(
        $"SELECT handler_id AS HandlerId, success AS Success, error_message AS ErrorMessage, tier AS Tier FROM {prefix}commit_handler_batch(@Results::jsonb)",
        new { Results = batchJson },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    // #720: ring the doorbells the commits queued, after the commits.
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    // 570 (#2556): tier 0 is the fenced outcome: nothing committed, and the message stays for the current owner.
    return [.. rows.Select(r => new HandlerBatchResult(r.HandlerId, r.Success, r.ErrorMessage, Fenced: r.Tier == FENCED_TIER))];
  }

  /// <inheritdoc />
  public async Task FlushCompletionsAsync(FlushCompletionsRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    Guid[] outboxIds = request.OutboxIds switch { null => [], Guid[] a => a, var ids => [.. ids] };
    Guid[] perspIds = request.PerspectiveEventWorkIds switch { null => [], Guid[] p => p, var ids => [.. ids] };
    // #2556: each cursor and failure names the epoch its work was claimed under.
    var cursorsJson = request.PerspectiveCursors is null
      ? "[]" : _serializePerspectiveCompletions([.. TenureFill.Cursors(_tenures, request.PerspectiveCursors)]);
    IReadOnlyList<CategoryFailures>? failures = request.FailuresByCategory?
      .Select(g => g with { Items = TenureFill.Failures(_tenures, g.Items) }).ToList();
    var failuresJson = _buildFailuresByCategoryJson(failures);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    using (CoordinatorOwnershipNotices.WatchFencedWrites(__scope.Connection, _metrics, _logger, nameof(FlushCompletionsAsync))) {
      await connection.ExecuteAsync(
        $"SELECT {prefix}flush_completions(@Outbox, @Cursors::jsonb, @Persp, @Failures::jsonb, @OutboxEpochs, @PerspEpochs)",
        new {
          Outbox = outboxIds,
          Cursors = cursorsJson,
          Persp = perspIds,
          Failures = failuresJson,
          // 570 (#2556): the epoch each id was claimed under; failures and cursors name their own.
          OutboxEpochs = _epochs(TenureFill.Epochs(_tenures, outboxIds, request.OutboxEpochs)),
          PerspEpochs = _epochs(TenureFill.Epochs(_tenures, perspIds, request.PerspectiveEventWorkEpochs))
        },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    }
    TenureFill.Forget(_tenures, outboxIds.Concat(perspIds).Concat(TenureFill.WorkOf(failures)));
    // #720: ring the doorbells the flush queued, after its commit.
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<SyncInquiryResult>> ResolveSyncInquiriesAsync(
    IReadOnlyList<Whizbang.Core.Perspectives.Sync.SyncInquiry> inquiries,
    CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(inquiries);
    if (inquiries.Count == 0) {
      return [];
    }
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    var json = _buildInquiriesJson(inquiries);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    var rows = await connection.QueryAsync<SyncInquiryRow>(
      $"SELECT inquiry_id AS InquiryId, stream_id AS StreamId, pending_count AS PendingCount, processed_count AS ProcessedCount FROM {prefix}resolve_sync_inquiries(@Inq::jsonb)",
      new { Inq = json },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return [.. rows.Select(r => new SyncInquiryResult {
      InquiryId = r.InquiryId,
      StreamId = r.StreamId,
      PendingCount = r.PendingCount,
      ProcessedCount = r.ProcessedCount
    })];
  }

  /// <inheritdoc />
  /// <docs>fundamentals/perspectives/perspective-sync#applied-ledger</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperAppliedEventStatusTests.cs</tests>
  public async ValueTask<Whizbang.Core.Perspectives.Sync.AppliedEventStatus?> GetAppliedEventStatusAsync(
    Whizbang.Core.Perspectives.Sync.AppliedEventInquiry inquiry, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(inquiry);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var prefix = await _prefixAsync(__scope.Connection, cancellationToken);
    var row = await __scope.Attributed.QuerySingleAsync<AppliedStatusRow>(
      $"SELECT event_id AS EventId, state AS State FROM {prefix}wh_perspective_applied_status(@Name::text, @EventId::uuid, @StreamId::uuid, @Version::integer)",
      new { Name = inquiry.PerspectiveName, inquiry.EventId, inquiry.StreamId, Version = inquiry.StreamPosition },
      commandTimeout: CoordinatorCommandTimeout.SECONDS);
    return new Whizbang.Core.Perspectives.Sync.AppliedEventStatus(
      (Whizbang.Core.Perspectives.Sync.AppliedEventState)row.State, row.EventId);
  }

  internal sealed record AppliedStatusRow(Guid? EventId, short State);

  /// <inheritdoc />
  public async Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    using var __ = _gate is null ? default : await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
    await using var __scope = await Whizbang.Data.Postgres.CoordinatorConnectionScope.AcquireAsync(_connectionString, cancellationToken);
    var connection = __scope.Attributed;
    var prefix = await _prefixAsync(connection, cancellationToken);
    // #2937: the call says in its own response whether it queued a doorbell; the ring runs only when it did.
    using var doorbells = Whizbang.Data.Postgres.DoorbellRinger.Watch(__scope.Connection);
    // 196 (#1226): the claim no longer writes this instance's registration row; it raises a notice
    // when the row is missing or stale, and the caller registers after the claim.
    var registrationStale = false;
    // 203 (#1254): the cached partition assignment was superseded or expired; the claim ranked itself.
    var assignmentStale = false;
    // #2554: in map mode the claim found no valid partition map, so it claimed nothing and the instance waits.
    var mapUnavailable = false;
    void OnClaimNotice(object? sender, NpgsqlNoticeEventArgs e) {
      mapUnavailable |= string.Equals(e.Notice.MessageText, CoordinatorOwnershipNotices.PARTITION_MAP_UNAVAILABLE, StringComparison.Ordinal);
      registrationStale |= string.Equals(e.Notice.MessageText, REGISTRATION_STALE_NOTICE, StringComparison.Ordinal);
      assignmentStale |= string.Equals(e.Notice.MessageText, PARTITION_ASSIGNMENT_STALE_NOTICE, StringComparison.Ordinal);
    }
    __scope.Connection.Notice += OnClaimNotice;
    // #2611: a stale queue table the claim's statistics refresh could not analyze is counted and warned, once per back-off.
    var statisticsSkips = QueueStatisticsRefreshNotices.Watch(__scope.Connection, _metrics, _logger);
    // #3155: a perspective claim that ran without its stream-order indexes is counted, and warned the first time.
    var unindexedClaims = PerspectiveClaimIndexNotices.Watch(__scope.Connection, _metrics, _logger);
    // #2832: the inbox's copy into the event store runs inside the claim; a collision it refuses is counted here.
    using var collisions = DerivedIdCollisionNotices.Watch(__scope.Connection, _metrics, _logger);
    IEnumerable<ClaimWorkRow> rows;
    try {
      // Phase C lands the full envelope-deserializing path. For now Dapper backend
      // returns perspective_stream rows + throws on outbox/inbox to keep callers safe.
      rows = await connection.QueryAsync<ClaimWorkRow>(
        // 570 (#2556): each row carries the epoch this instance holds its partition at, read in the claim's own statement.
        ClaimedTenures.ProjectEpochs(
          prefix,
          "c.source AS Source, c.work_id AS WorkId, c.work_stream_id AS StreamId",
          prefix + "claim_work(@Id, @Svc, @Host, @Pid, @Max, @Part, @Lease, @Fresh, @Rows, @Steal, @Persp, "
          + "p_assignment_epoch => @AssignmentEpoch, p_assignment_revision => @AssignmentRevision, p_alive_lock_held => @AliveLockHeld, "
          + "p_lifecycle_phase => @LifecyclePhase, p_acquire_inbox => @AcquireInbox, p_derivation_scheme => @DerivationScheme, "
          + "p_drain_stores => @DrainStores, p_minimum_share => @MinimumWorkShare, p_outbox_head_overfetch => @OutboxHeadOverfetch, "
          + "p_in_flight_outbox_streams => @InFlightOutboxStreams, p_in_flight_inbox_streams => @InFlightInboxStreams, "
          + "p_in_flight_perspective_streams => @InFlightPerspectiveStreams)",
          "@Id", "@Part", epochColumn: "PartitionEpoch", partitionColumn: "TenurePartition"),
        new {
          Id = request.InstanceId,
          Svc = request.ServiceName,
          Host = request.HostName,
          Pid = request.ProcessId,
          Max = request.MaxStreams,
          Part = request.PartitionCount,
          Lease = request.LeaseSeconds,
          Fresh = request.FreshWorkShare,
          // 145: acquisition row bound (null = bounded by the stream count) and the steal flag.
          Rows = request.MaxAcquireRows,
          Steal = request.AllowSteal,
          Persp = request.MaxPerspectiveStreams,
          // 203 (#1254): the cached partition assignment's version, fenced in the claim. Null ranks as before.
          AssignmentEpoch = request.PartitionAssignment?.Epoch,
          AssignmentRevision = request.PartitionAssignment?.Revision,
          // 204 (#1286): a direct caller holding its alive-lock is not reported stale between slow beats.
          request.AliveLockHeld,
          // 229 (#1638): a row recording another phase than the caller's is reported stale; null: liveness alone.
          request.LifecyclePhase,
          // 390 (#1853): no new inbox rows while the caller's inbox working set is at its byte budget.
          request.AcquireInbox,
          // 740 (#2633): this build's derivation scheme, stamped on an inbox row's first claim.
          DerivationScheme = Whizbang.Data.Postgres.InboxDerivationSchemeSql.CurrentScheme,
          // 1120 (#2958, D5): whether the caller's drain stores what it fetches; the claim then runs no store pass.
          request.DrainStores,
          // 1232 (#3007): the share of the inbox acquisition's bound fresh and re-taken rows are each guaranteed.
          request.MinimumWorkShare,
          // 1340 (#3104): how many candidate rows per outbox stream head the claim reads, as the host configured.
          request.OutboxHeadOverfetch,
          // 1486 (#3194): leased streams whose drain/rewind/dispatch is actively in flight on this instance.
          InFlightOutboxStreams = request.InFlightOutboxStreams?.Count > 0 ? request.InFlightOutboxStreams.ToArray() : null,
          InFlightInboxStreams = request.InFlightInboxStreams?.Count > 0 ? request.InFlightInboxStreams.ToArray() : null,
          InFlightPerspectiveStreams = request.InFlightPerspectiveStreams?.Count > 0 ? request.InFlightPerspectiveStreams.ToArray() : null,
        },
        commandTimeout: CoordinatorCommandTimeout.SECONDS);
    } finally {
      __scope.Connection.Notice -= OnClaimNotice;
      statisticsSkips.Dispose();
      unindexedClaims.Dispose();
    }
    // #2554: a claim that waited for a map is counted, and warned once per streak; one that had a map ends the streak.
    CoordinatorOwnershipNotices.ReportPartitionMap(mapUnavailable, _metrics, _logger);
    // 463: the claim returns outbox, inbox and perspective_stream rows only (it no longer returns receptor work).
    var claimed = rows.ToList();
    var perspectiveStreamIds = claimed.Where(r => r.Source == "perspective_stream").Select(r => r.StreamId).OfType<Guid>().ToList();
    if (claimed.Exists(r => r.Source is "outbox" or "inbox")) {
      throw new NotImplementedException(
        "DapperWorkCoordinator.ClaimWorkAsync: full envelope deserialization for outbox/inbox lands in Phase C polish. " +
        "Until then this coordinator claims perspective streams only; the EF Core work coordinator claims outbox and inbox work.");
    }
    // #720: a claim that leased work may have queued ownership doorbells; ring them after its commit (#2937: only then).
    await doorbells.RingIfQueuedAsync(prefix + DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken);
    return TenureFill.RecordClaim(_tenures, new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      PerspectiveStreamIds = perspectiveStreamIds,
      InstanceRegistrationStale = registrationStale,
      PartitionAssignmentStale = assignmentStale,
      PartitionMapUnavailable = mapUnavailable,
      // 570 (#2556): the epoch each claimed stream's partition was held at; empty off map mode.
      StreamEpochs = ClaimedTenures.Epochs(claimed, r => r.StreamId, r => r.PartitionEpoch),
      StreamPartitions = ClaimedTenures.Partitions(claimed, r => r.StreamId, r => r.PartitionEpoch is null ? null : r.TenurePartition)
    });
  }

  /// <summary>Raised by <c>claim_work</c> when the calling instance's registration is missing or stale (196).</summary>
  internal const string REGISTRATION_STALE_NOTICE = "whizbang.instance_registration_stale=true";

  /// <summary>Raised by <c>claim_work</c> when the partition assignment version it was handed is no longer current (203).</summary>
  internal const string PARTITION_ASSIGNMENT_STALE_NOTICE = "whizbang.partition_assignment_stale=true";

  /// <summary>The tier <c>commit_handler_batch</c> returns for a fenced item (570, #2556).</summary>
  internal const int FENCED_TIER = 0;

  // 570 (#2556): the epochs a write was made under, by position; null when the caller names none, so nothing is fenced.
  private static long?[]? _epochs(IReadOnlyList<long?>? epochs) => epochs is null ? null : epochs as long?[] ?? [.. epochs];

  // --- helpers shared by the new methods ---

  private string _buildHandlerCommitPayload(HandlerCommitRequest request) {
    // #2556: the commit names its inbox message's claimed epoch, unless the caller named one.
    request = TenureFill.Handler(_tenures, request);
    var sb = new System.Text.StringBuilder("{");
    sb.Append("\"handler_id\":\"").Append(request.HandlerId).Append('"');
    sb.Append(",\"instance_id\":\"").Append(request.InstanceId).Append('"');
    sb.Append(",\"service_name\":\"").Append(_jsonEscape(request.ServiceName)).Append('"');
    sb.Append(",\"host_name\":\"").Append(_jsonEscape(request.HostName)).Append('"');
    sb.Append(",\"process_id\":").Append(request.ProcessId);
    sb.Append(",\"partition_count\":").Append(request.PartitionCount);
    sb.Append(",\"debug_mode\":").Append(request.DebugMode ? JSON_TRUE : JSON_FALSE);
    // 570 (#2556): the epoch the message was claimed under; a commit under one that moved on commits nothing.
    if (request.PartitionEpoch is { } partitionEpoch) {
      sb.Append(",\"partition_epoch\":").Append(partitionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    sb.Append(",\"inbox_completion\":{")
      .Append("\"MessageId\":\"").Append(request.InboxCompletion.MessageId).Append("\",")
      .Append("\"Status\":").Append(request.InboxCompletion.Status)
      .Append('}');
    var newOutboxArr = request.NewOutboxMessages?.ToArray() ?? [];
    sb.Append(",\"new_outbox_messages\":").Append(_serializeNewOutboxMessages(newOutboxArr));
    var newInboxArr = request.NewInboxMessages?.ToArray() ?? [];
    sb.Append(",\"new_inbox_messages\":").Append(_serializeNewInboxMessages(newInboxArr));
    sb.Append('}');
    return sb.ToString();
  }

  private string _buildFailuresByCategoryJson(IReadOnlyList<CategoryFailures>? failures) {
    if (failures is null || failures.Count == 0) {
      return "[]";
    }
    var sb = new System.Text.StringBuilder("[");
    for (var i = 0; i < failures.Count; i++) {
      if (i > 0) {
        sb.Append(',');
      }
      sb.Append("{\"Category\":\"").Append(failures[i].Category.ToSqlCategory()).Append("\",")
        .Append("\"Items\":").Append(SerializeFailures([.. failures[i].Items])).Append('}');
    }
    sb.Append(']');
    return sb.ToString();
  }

  private static string _buildInquiriesJson(IReadOnlyList<Whizbang.Core.Perspectives.Sync.SyncInquiry> inquiries) {
    var sb = new System.Text.StringBuilder("[");
    for (var i = 0; i < inquiries.Count; i++) {
      if (i > 0) {
        sb.Append(',');
      }
      var inq = inquiries[i];
      sb.Append("{\"InquiryId\":\"").Append(inq.InquiryId).Append("\",")
        .Append("\"StreamId\":\"").Append(inq.StreamId).Append("\",")
        .Append("\"PerspectiveName\":\"").Append(_jsonEscape(inq.PerspectiveName)).Append("\",")
        .Append("\"DiscoverPendingFromOutbox\":").Append(inq.DiscoverPendingFromOutbox ? JSON_TRUE : JSON_FALSE).Append(',')
        .Append("\"IncludePendingEventIds\":").Append(inq.IncludePendingEventIds ? JSON_TRUE : JSON_FALSE).Append(',')
        .Append("\"IncludeProcessedEventIds\":").Append(inq.IncludeProcessedEventIds ? JSON_TRUE : JSON_FALSE);
      sb.Append('}');
    }
    sb.Append(']');
    return sb.ToString();
  }

  private static string _jsonEscape(string s) =>
    s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

  internal sealed record HandoverRow(int Partition, long Epoch, Guid NextOwner);

  internal sealed record OutstandingWorkRow(long InboxRows, long OutboxRows, long PerspectiveRows);

  internal sealed record LeaveRow(int Owned, int OtherLiveCandidates);

  internal sealed record HandlerBatchRow(Guid HandlerId, bool Success, string? ErrorMessage, int Tier);
  internal sealed record SyncInquiryRow(Guid InquiryId, Guid StreamId, int PendingCount, int ProcessedCount);
  internal sealed record ClaimWorkRow(string Source, Guid? WorkId, Guid? StreamId, long? PartitionEpoch, int? TenurePartition);

  #endregion
}

/// <summary>
/// Internal DTO with the row shape of the removed process_work_batch function's results, in
/// snake_case naming (PostgreSQL convention). Nothing in this coordinator hydrates it any more:
/// claim_work results map to <c>ClaimWorkRow</c>.
/// </summary>
internal class WorkBatchRow {
  public int instance_rank { get; set; }
  public int active_instance_count { get; set; }
  public required string source { get; set; }  // 'outbox', 'inbox', 'receptor', 'perspective'
  public Guid? work_id { get; set; }  // NULL for stream-only perspective rows (drain mode)
  public Guid? work_stream_id { get; set; }
  public int? partition_number { get; set; }  // Partition assignment for load balancing
  public string? destination { get; set; }  // Topic name (outbox) or handler name (inbox)
  public string? message_type { get; set; }  // Assembly qualified name or perspective name
  public string? envelope_type { get; set; }  // Assembly qualified name of envelope type (for outbox only)
  public string? message_data { get; set; }  // Complete serialized MessageEnvelope<T> as JSON
  public string? metadata { get; set; }
  public int status { get; set; }  // MessageProcessingStatus flags
  public int attempts { get; set; }
  public bool is_newly_stored { get; set; }
  public bool is_orphaned { get; set; }
  public string? perspective_name { get; set; }
}

/// <summary>
/// Internal DTO for mapping get_stream_events function results.
/// Matches the function's return type structure with snake_case naming (PostgreSQL convention).
/// </summary>
internal class StreamEventRow {
  public Guid out_stream_id { get; set; }
  public Guid out_event_id { get; set; }
  public string out_event_type { get; set; } = string.Empty;
  // #2591: NULL when the reap has deleted the event's body.
  public string? out_event_data { get; set; }
  public string? out_metadata { get; set; }
  public string? out_scope { get; set; }
  public Guid out_event_work_id { get; set; }
  // v0.502 slice C.4c — wh_perspective_events.attempts surfaced by get_stream_events
  // for the perspective worker's pre-apply DLQ check. Dapper hydrates by column name —
  // S3459 false positive suppressed (same pattern as out_commit_sequence above).
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
    Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
  public int out_attempts { get; set; }
  // 139 — wh_perspective_events.failures: apply failures only, the dead-letter decision's input.
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
    Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
  public int out_failures { get; set; }
  // 576 (#2551): the event's version, its stream position.
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
    Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
  public long? out_version { get; set; }
  // 902 (#2788): the pair's cursor generation; null when it has no cursor.
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
    Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
  public long? out_cursor_generation { get; set; }
  // 1052 (#2933): the cursor's commit sequence when the row is below it yet follows it in its origin's order.
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3459:Unassigned members should be removed",
    Justification = "Hydrated by Dapper at runtime via column name mapping; not visible to static analysis.")]
  public long? out_follows_cursor_at { get; set; }
}

/// <summary>
/// DTO for querying perspective cursor info.
/// Uses snake_case to match PostgreSQL column names.
/// </summary>
internal class CursorQueryResult {
  public Guid stream_id { get; set; }
  public string perspective_name { get; set; } = string.Empty;
  public Guid? last_event_id { get; set; }
  public short status { get; set; }
  public Guid? rewind_trigger_event_id { get; set; }
  public long? replayed_through_commit_sequence { get; set; }
  // #2788: COALESCE(lc.generation, 0) in the select, so never null.
  public long generation { get; set; }
  // #2788: true while a rebuild of a strict perspective holds the cursor.
  public bool held_by_rebuild { get; set; }
}

/// <summary>
/// Holds all serialized JSON data for a call to the removed process_work_batch function.
/// Nothing in this coordinator builds it any more; only its shape is kept.
/// </summary>
internal sealed record SerializedWorkBatchData(
  string OutboxCompletions,
  string OutboxFailures,
  string InboxCompletions,
  string InboxFailures,
  string PerspectiveEventCompletions,
  string PerspectiveCompletions,
  string PerspectiveFailures,
  string NewOutboxMessages,
  string NewInboxMessages,
  string Metadata,
  string RenewOutboxLeaseIds,
  string RenewInboxLeaseIds,
  string SyncInquiries
);

