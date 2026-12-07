// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Testing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A fenced perspective write (#2556) on the drain path is an expected outcome, not an error (#2878): the partition's
/// ownership moved on since the work was claimed, nothing was written, and the current owner applies the work. The
/// worker observes it where it is raised, says so at Information, and reports the pair's rows through the failure
/// channel as for any ended apply, whose report the database fences too.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.DrainGroups.cs</code-under-test>
public partial class PerspectiveWorkerDeepPathDrainTests {
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_FencedWrite_IsSaidAtInformation_NotAsAnErrorAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var workId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, workId)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("fenced"))]);
    var (runner, registry) = _storedFormRunner();
    runner.NextException = new PartitionOwnershipLostException(streamId);
    var logger = new FakeLogger<PerspectiveWorker>();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry, logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await harness.FailureCapture.WaitForCountAsync(1, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var records = logger.Collector.GetSnapshot();
    await Assert.That(records.Any(r => r.Level >= Microsoft.Extensions.Logging.LogLevel.Warning)).IsFalse()
      .Because("a fenced write is the expected end of a stale owner's apply, not a failure to warn about");
    var fenced = records.Where(r => r.Message.Contains("was fenced", StringComparison.Ordinal)).ToList();
    await Assert.That(fenced.Count).IsEqualTo(1);
    await Assert.That(fenced[0].Level).IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Information);
    await Assert.That(fenced[0].Message).Contains(streamId.ToString(), StringComparison.Ordinal);

    var (category, reported) = harness.FailureCapture.Items.Single();
    await Assert.That(category).IsEqualTo(WorkCategory.PerspectiveEvent);
    await Assert.That(reported.MessageId).IsEqualTo(workId)
      .Because("the pair's rows are reported as for any ended apply; the database fences a stale owner's report");
  }
}
