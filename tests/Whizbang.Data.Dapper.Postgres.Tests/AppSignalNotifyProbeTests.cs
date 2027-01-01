// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Tests.PostgresNotifications;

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
      return PgNotificationWait.WaitIgnoringCancellationAsync(connection, CancellationToken.None);
    }, cancellationToken);
    await waiting.Task.WaitAsync(cancellationToken);

    // The bound fails a hang instead of hanging the run; a probe that stops finishes far inside it.
    var disposal = probe.DisposeAsync().AsTask();
    try {
      await disposal.WaitAsync(_disposeBound, cancellationToken);
    } catch (TimeoutException ex) {
      throw new TimeoutException(
        $"Disposing the probe did not end its wait within {_disposeBound.TotalSeconds:0} s.", ex);
    }

    await Assert.That(disposal.IsCompletedSuccessfully).IsTrue()
      .Because("disposing the probe must end its wait even when the wait never sees the cancellation");
  }
}
