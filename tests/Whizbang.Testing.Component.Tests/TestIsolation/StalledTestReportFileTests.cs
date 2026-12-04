// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Tests.Shared;

namespace Whizbang.Testing.Tests.TestIsolation;

/// <summary>
/// Where a stalled module's report goes (tests/StalledTestReport.cs, #2733): a file named for the module and its
/// process in the directory the run names, which the suites upload when a job fails, beside the hang dumps.
/// </summary>
public class StalledTestReportFileTests {
  [Test]
  public async Task FileSink_WritesTheReportToAFileNamedForTheModuleAndProcessAsync() {
    var directory = Path.Combine(Path.GetTempPath(), $"whizbang-stalled-{Guid.NewGuid():N}");
    try {
      var sink = StalledTestMonitor.FileSink(directory, "Some.Module.Tests", 4242);

      sink("first report");
      sink("second report");

      var file = Path.Combine(directory, "Some.Module.Tests_4242_stalled.log");
      await Assert.That(File.Exists(file)).IsTrue().Because("the sink creates the directory and the file");
      var text = await File.ReadAllTextAsync(file);
      await Assert.That(text).Contains("first report");
      await Assert.That(text).Contains("second report").Because("a later stall appends, never replaces, an earlier one");
    } finally {
      if (Directory.Exists(directory)) {
        Directory.Delete(directory, recursive: true);
      }
    }
  }

  [Test]
  public async Task FileSink_NoDirectory_WritesNoFileAndDoesNotThrowAsync() {
    var sink = StalledTestMonitor.FileSink(null, "Some.Module.Tests", 4242);

    await Assert.That(() => sink("a report")).ThrowsNothing();
  }
}
