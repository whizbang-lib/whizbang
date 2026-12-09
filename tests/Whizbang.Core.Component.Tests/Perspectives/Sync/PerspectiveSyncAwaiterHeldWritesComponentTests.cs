// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.Sync;

/// <summary>
/// Work a step started that outlives it still carries the step's collector (#2944): once the step released its writes,
/// a wait for them from that work, or from a step nested in it, is an ordinary wait and not refused as held. These tests
/// run that work on another flow of control, so they are Component tests; the single-flow ones stay in
/// <c>PerspectiveSyncAwaiterHeldWritesTests</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/Sync/PerspectiveSyncAwaiter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
[Category("Perspectives")]
public class PerspectiveSyncAwaiterHeldWritesComponentTests {
  private sealed class HeldPerspective;

  private static readonly TimeSpan _neverEnding = TimeSpan.FromDays(1);

  [Test]
  public async Task WaitForStreamAsync_FromWorkAReleasedStepStarted_DoesNotTreatItsReleasedWritesAsHeldAsync(CancellationToken cancellationToken) {
    // #2944: work the step started outlives it and still carries its collector; once the step released its writes,
    // nothing it held is held any more, so a wait for them is an ordinary wait.
    var streamId = Guid.CreateVersion7();
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));
    var detached = Task.Run(async () => {
      await released.Task;
      return await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding);
    }, CancellationToken.None);
    holding.Dispose();
    released.SetResult();

    var result = await detached.WaitAsync(cancellationToken);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitForStreamAsync_InAStepNestedInAReleasedOne_DoesNotTreatTheReleasedWritesAsHeldAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));
    var detached = Task.Run(async () => {
      using var nested = DispatchOutboxCollector.BeginCollecting();
      nestedOpen.SetResult();
      await released.Task;
      return await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding);
    }, CancellationToken.None);
    await nestedOpen.Task.WaitAsync(cancellationToken);
    holding.Dispose();
    released.SetResult();

    var result = await detached.WaitAsync(cancellationToken);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents)
      .Because("the step around the nested one already released what it held");
  }

  private static PerspectiveSyncAwaiter _awaiter() =>
    new(
      coordinator: new MockWorkCoordinator(),
      clock: new DebuggerAwareClock(new DebuggerAwareClockOptions { Mode = DebuggerDetectionMode.Disabled }),
      logger: NullLogger<PerspectiveSyncAwaiter>.Instance,
      syncEventTracker: new SyncEventTracker(),
      tracker: new ScopedEventTracker(),
      lifecycleContextAccessor: new AsyncLocalLifecycleContextAccessor());

  private static OutboxMessage _outbox(Guid messageId, Guid? streamId) => new() {
    MessageId = messageId,
    StreamId = streamId,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
  };
}
