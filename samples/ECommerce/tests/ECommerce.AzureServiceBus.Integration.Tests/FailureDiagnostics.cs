// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Integration.Tests.Fixtures;

namespace ECommerce.Integration.Tests;

/// <summary>
/// Writes the shared fixture's failure diagnostics for every test in this assembly that fails, times out or is canceled
/// (#3113), to <c>TestResults</c> beside the module, where CI's "Upload test failure diagnostics" step collects them.
/// </summary>
public static class FailureDiagnostics {
  /// <summary>The directory the diagnostics are written to.</summary>
  public static string Directory => Path.Combine(AppContext.BaseDirectory, "TestResults");

  /// <summary>Writes the diagnostics when the test did not pass and a shared fixture exists.</summary>
  [AfterEvery(Test)]
  public static async Task WriteOnFailureAsync(TestContext context) {
    ArgumentNullException.ThrowIfNull(context);
    if (context.Execution.Result?.State is not (TestState.Failed or TestState.Timeout or TestState.Cancelled) // review-checks:allow (TUnit names its enum member Cancelled)
        || SharedServiceBusFixtureSource.Current is not { } fixture) {
      return;
    }
    var path = await fixture.WriteFailureDiagnosticsAsync(context.Metadata.TestDetails.TestName, Directory);
    Console.WriteLine($"[FailureDiagnostics] Host logs and coordination state written to {path}");
  }
}
