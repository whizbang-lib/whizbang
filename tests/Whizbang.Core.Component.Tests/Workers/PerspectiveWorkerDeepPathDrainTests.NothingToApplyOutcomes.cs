// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2837: which fetched rows a service with converters settles as having nothing to apply, and which it leaves: a row
/// with no perspective of its own has no cursor whose rewind could be waiting for it, and a row of a type no converter
/// reads is not read again as stored.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.FlaggedRewinds.cs</code-under-test>
public partial class PerspectiveWorkerDeepPathDrainTests {
  /// <summary>
  /// A row a converter declined is held back only for the rewind its own perspective's cursor asks for. One that names no
  /// perspective has no such cursor, so it is completed with the others, even on a stream whose perspective is flagged.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ARowAConverterDeclinedThatNamesNoPerspective_IsCompleted_WhateverTheStreamsCursorsAskForAsync(
      CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (unnamedEvent, unnamedWork, flaggedEvent, flaggedWork) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var replaced = TypeNameFormatter.Format(typeof(ReplacedByDeepEvent));
    var coordinator = _flaggedAt(streamId, flaggedEvent);
    coordinator.EnqueueStreamEvents([
      _raw(streamId, unnamedEvent, unnamedWork) with { EventType = replaced, PerspectiveName = null },
      _raw(streamId, flaggedEvent, flaggedWork) with { EventType = replaced }]);
    var eventStore = new DrainEventStore();
    // The read without the type the converter declined, and then the one that asks for it.
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([_envelope(unnamedEvent, new ReplacedByDeepEvent()), _envelope(flaggedEvent, new ReplacedByDeepEvent())]);
    var runner = new DrainRunner { RewindCompletionStatus = PerspectiveProcessingStatus.None };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), upcasters: new MessageUpcasterPipeline([new DecliningConverter()]));

    await _drainOnceAsync(worker, harness, streamId,
      Task.WhenAll(coordinator.FirstCompletion, harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, unnamedWork)), cancellationToken);

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([unnamedWork])
      .Because("the flagged perspective's own row is its rewind's to complete; the row that names no perspective is nobody's to wait for");
    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
  }

  /// <summary>
  /// A service with converters reads again, as stored, only the rows a converter reads. A row of a type nothing here knows
  /// is not one of them: it is read once and left for an instance that knows it, exactly as without converters.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_WithConverters_ARowOfATypeNoConverterReads_IsNotReadAgain_AndIsLeftAsBeforeAsync(CancellationToken cancellationToken) {
    var (streamId, eventId, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    var (eventStore, companionWork) = _withACompanionStream(coordinator, _raw(streamId, eventId, work) with { EventType = UNREAD_EVENT_TYPE });
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), upcasters: new MessageUpcasterPipeline([new DecliningConverter()]));

    await _drainOnceAsync(worker, harness, streamId, harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork), cancellationToken);

    await Assert.That(eventStore.DeserializeCallCount).IsEqualTo(1)
      .Because("no converter reads the type, so there is nothing a second read asking for the converters' types could find");
    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([companionWork])
      .Because("a type a newer instance may read is left for it (the rolling-deploy hedge)");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    await Assert.That(runner.RewindCalls).IsEmpty();
  }
}
