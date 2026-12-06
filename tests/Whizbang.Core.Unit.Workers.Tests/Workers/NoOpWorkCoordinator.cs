// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Minimal no-op IWorkCoordinator stub for tests that only need IWorkCoordinatorStrategy
/// but where TransportConsumerWorker resolves IWorkCoordinator from DI.
/// </summary>
// Not sealed: tests derive from it. The file is also compiled into test assemblies where nothing does (#2392).
#pragma warning disable CA1852 // Type can be sealed
internal class NoOpWorkCoordinator : IWorkCoordinator {
#pragma warning restore CA1852
  /// <summary>Number of inbox messages stored via StoreInboxMessagesAsync (cumulative across calls).</summary>
  public int StoredInboxCount { get; private set; }

  /// <summary>Number of times StoreInboxMessagesAsync was invoked. Distinguishes one-call-with-N-items
  /// (bulk insert) from N-calls-with-one-item (per-message inserts) — load-bearing for slice 6.</summary>
  public int StoreInboxCallCount { get; private set; }

  /// <summary>Per-call batch sizes for StoreInboxMessagesAsync. Tests assert exact shapes
  /// (e.g. one call of size 100, not 10 calls of size 10).</summary>
  public List<int> StoreInboxBatchSizes { get; } = [];

  /// <summary>All inbox messages stored via StoreInboxMessagesAsync, for test inspection.</summary>
  public List<InboxMessage> StoredMessages { get; } = [];

  public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
    Task.FromResult(new WorkBatch {
      OutboxWork = [],
      InboxWork = [],
      PerspectiveWork = [],
      SyncInquiryResults = null
    });

  /// <summary>When set, the next inbox store throws it (once) — a store failure such as a statement timeout.</summary>
  public Exception? FailNextInboxStore { get; set; }

  /// <summary>
  /// Messages this coordinator refuses to store. A call holding any of them fails whole, as the SQL store does (one
  /// statement), with the value-too-long error PostgreSQL raises for a type name longer than its column (#2871).
  /// </summary>
  public Func<InboxMessage, bool>? RefusesRow { get; init; }

  /// <summary>Every call to StoreInboxMessagesAsync, failed ones included, by its size.</summary>
  public List<int> StoreInboxAttemptSizes { get; } = [];

  public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) {
    StoreInboxAttemptSizes.Add(messages.Length);
    if (FailNextInboxStore is { } failure) {
      FailNextInboxStore = null;
      throw failure;
    }
    if (RefusesRow is { } refuses && messages.Any(refuses)) {
      throw new InvalidOperationException("Failed executing the inbox store.", new RefusedRowException());
    }
    StoreInboxCallCount++;
    StoreInboxBatchSizes.Add(messages.Length);
    StoredInboxCount += messages.Length;
    StoredMessages.AddRange(messages);
    return Task.CompletedTask;
  }

  /// <summary>Number of times StoreOutboxMessagesAsync was invoked.</summary>
  public int StoreOutboxCallCount { get; private set; }

  /// <summary>Captured arguments from the last StoreOutboxMessagesAsync call — for end-to-end
  /// wiring tests that verify the closure passes through correctly (partition count, message
  /// array contents).</summary>
  public int LastOutboxPartitionCount { get; private set; }

  /// <summary>All outbox messages ever stored via StoreOutboxMessagesAsync.</summary>
  public List<OutboxMessage> StoredOutboxMessages { get; } = [];

  public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) {
    StoreOutboxCallCount++;
    LastOutboxPartitionCount = partitionCount;
    StoredOutboxMessages.AddRange(messages);
    return Task.CompletedTask;
  }

  public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(new WorkCoordinatorStatistics());

  public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
    Task.FromResult<PerspectiveCursorInfo?>(null);

  /// <summary>Every message given dead-letter custody via <see cref="ImportBrokerDeadLetterAsync"/>.</summary>
  public List<Whizbang.Core.Transports.BrokerDeadLetterImport> DeadLetterImports { get; } = [];

  /// <summary>When true, custody is refused the way a coordinator without dead-letter support refuses it.</summary>
  public bool RefuseDeadLetterImports { get; init; }

  public Task<bool> ImportBrokerDeadLetterAsync(
      Whizbang.Core.Transports.BrokerDeadLetterImport import, CancellationToken cancellationToken = default) {
    if (RefuseDeadLetterImports) {
      throw new NotSupportedException("This coordinator does not support dead-letter custody.");
    }
    lock (DeadLetterImports) {
      DeadLetterImports.Add(import);
    }
    return Task.FromResult(true);
  }

  /// <summary>
  /// The value-too-long error PostgreSQL raises for a row the store cannot take (SQLSTATE 22001). Nested here rather than
  /// shared, so every test project that links this coordinator builds without linking anything else.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "A test double thrown and caught in-process; it is never serialized or built from a message.")]
  private sealed class RefusedRowException() : System.Data.Common.DbException("value too long for type character varying(500)") {
    public override string? SqlState => "22001";
  }
}
