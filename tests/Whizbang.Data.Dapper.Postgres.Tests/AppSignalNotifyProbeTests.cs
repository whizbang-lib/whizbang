// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3124: the probe the app-signal transaction tests listen through must stop when disposed, even when its wait misses the
/// cancellation. Npgsql 10.0.1's wait checks its token and then re-arms the read's own cancellation source, and re-arming
/// discards a cancel delivered in between, so the wait goes on reading an idle socket. A probe that relied on that cancel
/// alone hung its test to the timeout.
/// </summary>
public class AppSignalNotifyProbeTests : PostgresTestBase {
  private const string TOPIC = "probe_stop";

  /// <summary>Fails a disposal that hangs instead of hanging the run; a stopping probe finishes well inside it.</summary>
  private static readonly TimeSpan _disposeBound = TimeSpan.FromSeconds(45);

  [Test]
  [Timeout(120_000)]
  public async Task DisposeAsync_WhenTheWaitMissesItsCancellation_StillStopsAsync(CancellationToken cancellationToken) {
    // A wait that ignores its token makes the lost cancel certain rather than a race no test can time.
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var probe = await AppSignalNotifyProbe.ListenAsync(ConnectionString, TOPIC, (connection, _) => {
      waiting.TrySetResult();
      return connection.WaitAsync(CancellationToken.None);
    }, cancellationToken);
    await waiting.Task.WaitAsync(cancellationToken);

    var disposal = probe.DisposeAsync().AsTask();
    var finished = await Task.WhenAny(disposal, Task.Delay(_disposeBound, cancellationToken)) == disposal;

    await Assert.That(finished).IsTrue()
      .Because("disposing the probe must end its wait even when the wait never sees the cancellation");
    await disposal;
  }
}
