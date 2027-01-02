// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2988: the datastore's return does not wait for an event sink that is stuck on the lost datastore.</summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/OperatingStateEngine.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected</docs>
[Category("OperatingMode")]
public class OperatingStateStuckSinkTests {
  private static readonly DatastoreCondition _disconnected =
    new(false, true, DatastoreFailureReasons.CONNECTION_REFUSED, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

  /// <summary>A sink that records the event in the lost datastore takes its whole timeout to fail; the recovery does not wait for it.</summary>
  [Test]
  public async Task ASinkStuckOnTheLostDatastore_DoesNotHoldTheRecoveryAsync() {
    var sink = new StuckSink();
    using var engine = Engines.Build(sink: sink);

    _ = await engine.ApplyDatastoreAsync(_disconnected, CancellationToken.None);
    sink.Stuck = false;
    var back = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);

    await Assert.That(back.Mode).IsEqualTo(OperatingModes.NORMAL);
    sink.Release.SetResult();
  }

  private sealed class StuckSink : IOperatingModeEventSink {
    public bool Stuck { get; set; } = true;
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask OnEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) =>
      Stuck ? new ValueTask(Release.Task) : ValueTask.CompletedTask;
  }
}
