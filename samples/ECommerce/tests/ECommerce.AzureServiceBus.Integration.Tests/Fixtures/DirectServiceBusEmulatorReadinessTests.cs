// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// The emulator's readiness wait (#3306). It used to give up after a fixed 180 seconds of its own, a second bound inside
/// the setup's startup budget; on a loaded host SQL Server alone can take longer. The wait now ends when the emulator logs
/// that it is up, and only the setup's own deadline (the caller's token) bounds it.
/// </summary>
/// <code-under-test>samples/ECommerce/tests/ECommerce.AzureServiceBus.Integration.Tests/Fixtures/DirectServiceBusEmulatorFixture.cs</code-under-test>
public class DirectServiceBusEmulatorReadinessTests {
  [Test]
  public async Task AnEmulatorThatLogsReadyAfterThreeMinutesOfPolls_IsWaitedForAsync() {
    var reads = 0;

    await DirectServiceBusEmulatorFixture.WaitUntilReadyAsync(
      _ => Task.FromResult(++reads < 100 ? "SQL Server is starting" : DirectServiceBusEmulatorFixture.READY_LINE),
      _ => Task.CompletedTask,
      CancellationToken.None);

    await Assert.That(reads).IsEqualTo(100);
  }

  [Test]
  public async Task AnEmulatorThatNeverLogsReady_IsWaitedForUntilTheCallerGivesUpAsync() {
    using var deadline = new CancellationTokenSource();
    var reads = 0;

    var wait = DirectServiceBusEmulatorFixture.WaitUntilReadyAsync(
      _ => Task.FromResult(++reads == 500 ? _canceled(deadline) : "SQL Server is starting"),
      ct => Task.CompletedTask,
      deadline.Token);

    await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
    await Assert.That(reads).IsEqualTo(500);
  }

  private static string _canceled(CancellationTokenSource deadline) {
    deadline.Cancel();
    return "SQL Server is starting";
  }
}
