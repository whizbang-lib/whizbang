// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// #3301: a dedicated server's start ends on a real signal, and a start that cannot succeed says why. A server that
/// stops before it accepts connections ends its log, and the start fails then with the end of that log; a start past
/// its deadline fails with a timeout that names the server, as a container helper's start does.
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("DedicatedPostgresServerSweep")] // every start sweeps the whole host: a sweep in a parallel case removes this case's stand-ins
public class DedicatedPostgresServerStartTests {
  [Test]
  [ContainerStartTimeout(300_000)] // a hang guard only: the start ends when the server's log ends
  public async Task AServerThatStopsBeforeItIsReady_FailsWithTheEndOfItsLogAsync(CancellationToken cancellationToken) {
    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
      await using var server = await DedicatedPostgresServer.StartAsync(cancellationToken, "whizbang_no_such_setting=on");
    });

    await Assert.That(failure!.Message).Contains("whizbang_no_such_setting")
      .Because("the server refused the setting and stopped; its own words are the cause");
  }

  [Test]
  public async Task AStartPastItsDeadline_FailsWithATimeoutNamingTheServerAsync(CancellationToken cancellationToken) {
    var failure = await Assert.ThrowsAsync<TimeoutException>(async () => {
      await using var server = await DedicatedPostgresServer.StartAsync(TimeSpan.Zero, new FakeTimeProvider(), cancellationToken);
    });

    await Assert.That(failure!.Message).Contains("dedicated PostgreSQL server").And.Contains(TimeSpan.Zero.ToString());
  }

  [Test]
  public async Task ACallerThatCancels_GetsItsCancellation_NotAStartFailureAsync() {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(async () => {
      await using var server = await DedicatedPostgresServer.StartAsync(canceled.Token);
    });
  }
}
