// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// Locks what a container fixture's failed setup leaves behind (#2759): the step it stopped on, every step before it,
/// the exception and each container's log, in a file CI prints. A setup that fails before any test runs ends the
/// session with no test output at all, so without this report the cause cannot be read from CI.
/// </summary>
public class ContainerSetupReportTests {
  private sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private static readonly DateTimeOffset _start = new(2026, 12, 3, 1, 33, 1, TimeSpan.Zero);

  [Test]
  public async Task CurrentStep_BeforeAnyStep_SaysSetupHasNotStartedAsync() {
    var report = new ContainerSetupReport("Service Bus emulator");

    await Assert.That(report.CurrentStep).IsEqualTo("not started");
  }

  [Test]
  public async Task Step_BecomesTheCurrentStepAsync() {
    var report = new ContainerSetupReport("Service Bus emulator");

    report.Step("starting containers");
    report.Step("warming up the new emulator");

    await Assert.That(report.CurrentStep).IsEqualTo("warming up the new emulator");
  }

  [Test]
  public async Task Render_NamesWhatFailed_TheStepItStoppedOn_EveryStepInOrder_TheException_AndEachContainersLogAsync() {
    var clock = new FixedClock(_start);
    var report = new ContainerSetupReport("Service Bus emulator", clock);
    report.Step("starting containers");
    clock.Now = _start.AddSeconds(95);
    report.Step("warming up the new emulator");

    var text = report.Render(
      new TimeoutException("Warmup message to topic-00 never received"),
      [new ContainerLog("whizbang-test-servicebus-5672", "Emulator Service is Successfully Up!"),
       new ContainerLog("whizbang-test-mssql-5672", "SQL Server is now ready for client connections.")]);

    await Assert.That(text).Contains("Service Bus emulator setup failed while warming up the new emulator");
    await Assert.That(text).Contains("01:33:01 starting containers");
    await Assert.That(text).Contains("01:34:36 warming up the new emulator");
    await Assert.That(text.IndexOf("01:33:01 starting containers", StringComparison.Ordinal))
      .IsLessThan(text.IndexOf("01:34:36 warming up the new emulator", StringComparison.Ordinal));
    await Assert.That(text).Contains("System.TimeoutException: Warmup message to topic-00 never received");
    await Assert.That(text).Contains("== docker logs whizbang-test-servicebus-5672 ==");
    await Assert.That(text).Contains("Emulator Service is Successfully Up!");
    await Assert.That(text).Contains("== docker logs whizbang-test-mssql-5672 ==");
    await Assert.That(text).Contains("SQL Server is now ready for client connections.");
  }

  [Test]
  public async Task Render_AContainerWithNoLog_SaysSoInsteadOfPrintingNothingAsync() {
    var report = new ContainerSetupReport("Service Bus emulator");

    var text = report.Render(new InvalidOperationException("compose failed"), [new ContainerLog("whizbang-test-mssql-5672", "")]);

    await Assert.That(text).Contains("== docker logs whizbang-test-mssql-5672 ==");
    await Assert.That(text).Contains("(no output)");
  }

  [Test]
  public async Task WriteAsync_WritesTheRenderedReportIntoTheDirectory_CreatingIt_AndReturnsThePathAsync() {
    var directory = Path.Combine(Path.GetTempPath(), $"setup-report-{Guid.NewGuid():N}", "TestResults");
    var report = new ContainerSetupReport("Service Bus emulator");
    report.Step("starting containers");
    var failure = new InvalidOperationException("compose failed");
    ContainerLog[] logs = [new("whizbang-test-servicebus-5672", "pull access denied")];

    try {
      var path = await report.WriteAsync(directory, "servicebus-emulator-setup-5672.log", failure, logs);

      await Assert.That(path).IsEqualTo(Path.Combine(directory, "servicebus-emulator-setup-5672.log"));
      await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(report.Render(failure, logs));
    } finally {
      Directory.Delete(Path.GetDirectoryName(directory)!, recursive: true);
    }
  }
}
