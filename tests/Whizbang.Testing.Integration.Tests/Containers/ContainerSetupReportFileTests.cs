// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Integration.Tests.Containers;

/// <summary>
/// Locks that a failed container setup's report reaches a file CI can print and upload (#2759). It uses the real file
/// system, so it lives here; what the report says is locked by the unit tests in <c>ContainerSetupReportTests</c>.
/// </summary>
public class ContainerSetupReportFileTests {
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
