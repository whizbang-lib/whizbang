// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3421: the failure flush lets go of an inbox row once its failure is stored, or once it never will be, and of no other:
/// one whose flush is being tried again stays held, and a failure of another category touches no inbox row.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/FailureFlushWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
[Category("Workers")]
public class FailureFlushWorkerHeldRowsTests {
  /// <summary>Notes whether the row is held each time a failure is written, and refuses as many writes as it is told to.</summary>
  private sealed class Store(InboxChannelWriter rows, Guid row, int refusals) : IWorkCoordinator {
    public List<bool> HeldAtEachWrite { get; } = [];

    public Task ReportFailuresAsync(WorkCategory category, IReadOnlyList<MessageFailure> failures, CancellationToken cancellationToken = default) {
      HeldAtEachWrite.Add(rows.IsInFlight(row));
      return HeldAtEachWrite.Count <= refusals ? throw new TimeoutException("the store did not answer") : Task.CompletedTask;
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }

  /// <summary>Fails one held row in <paramref name="category"/> and stops the worker, whose stop drains the flush.</summary>
  private static async Task<(bool HeldAfter, List<bool> HeldAtEachWrite)> _failAsync(
      int refusals = 0, int maxFlushAttempts = 5, bool enabled = true, WorkCategory category = WorkCategory.Inbox) {
    var rows = new InboxChannelWriter();
    var id = (Guid)TrackedGuid.New();
    await rows.WriteAsync(new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Contracts.Orders.OrderPlaced, Contracts",
    });
    _ = rows.TryBeginDispatch(id);
    _ = rows.HoldUntilFailureLands(id);
    var store = new Store(rows, id, refusals);
    await using var provider = new ServiceCollection().AddSingleton<IWorkCoordinator>(store).BuildServiceProvider();
    var worker = new FailureFlushWorker(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new FailureFlushWorkerOptions {
      Enabled = enabled,
      Flusher = new BatchFlusherOptions { CoalesceWindowMs = 0, MaxFlushAttempts = maxFlushAttempts, FlushRetryBackoffMs = 1 },
    }), NullLogger<FailureFlushWorker>.Instance, NoOpPinnedConnectionPool.Instance) { InboxRows = rows };

    await worker.StartAsync(CancellationToken.None);
    await worker.EnqueueAsync(category, new MessageFailure { MessageId = id, CompletedStatus = MessageProcessingStatus.None, Error = "it failed" });
    await worker.StopAsync(CancellationToken.None);
    return (rows.IsInFlight(id), store.HeldAtEachWrite);
  }

  [Test]
  public async Task AFlushThatLands_LetsTheRowGo_AndNotBeforeAsync() {
    var (heldAfter, heldAtEachWrite) = await _failAsync();

    await Assert.That(heldAtEachWrite).IsEquivalentTo([true]);
    await Assert.That(heldAfter).IsFalse();
  }

  [Test]
  public async Task AFlushThatThrows_KeepsTheRowHeld_UntilTheOneThatLandsAsync() {
    var (heldAfter, heldAtEachWrite) = await _failAsync(refusals: 1);

    await Assert.That(heldAtEachWrite).IsEquivalentTo([true, true]).Because("a flush being tried again is still waiting to land");
    await Assert.That(heldAfter).IsFalse();
  }

  [Test]
  public async Task ABatchThatIsGivenUp_LetsTheRowGoAsync() {
    var (heldAfter, heldAtEachWrite) = await _failAsync(refusals: 1, maxFlushAttempts: 1);

    await Assert.That(heldAtEachWrite).IsEquivalentTo([true]);
    await Assert.That(heldAfter).IsFalse();
  }

  [Test]
  public async Task AFlushThatIsSwitchedOff_LetsTheRowGoAsync() {
    var (heldAfter, heldAtEachWrite) = await _failAsync(enabled: false);

    await Assert.That(heldAtEachWrite).IsEmpty();
    await Assert.That(heldAfter).IsFalse();
  }

  [Test]
  public async Task AFailureOfAnotherCategory_LeavesTheInboxRowAloneAsync() {
    var (heldAfter, _) = await _failAsync(category: WorkCategory.Outbox);

    await Assert.That(heldAfter).IsTrue();
  }
}
