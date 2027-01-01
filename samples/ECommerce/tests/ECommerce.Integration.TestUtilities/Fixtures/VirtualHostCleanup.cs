// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;

namespace ECommerce.Integration.TestUtilities.Fixtures;

/// <summary>
/// Deletes the virtual host a fixture made for itself on the shared broker, when the fixture is disposed.
/// </summary>
/// <tests>samples/ECommerce/tests/ECommerce.Integration.TestUtilities.Tests/Fixtures/VirtualHostCleanupTests.cs</tests>
public static class VirtualHostCleanup {
  /// <summary>
  /// Deletes <paramref name="virtualHost"/> through <paramref name="management"/>. A broker that refuses, cannot be
  /// reached or does not answer in time is written to <paramref name="log"/> with the host's name, so a leftover is
  /// traceable; it is not thrown, so disposing never masks the result of the test that just ran and the rest of the
  /// fixture's cleanup still happens.
  /// </summary>
  /// <param name="management">A client of the broker's management API.</param>
  /// <param name="virtualHost">The virtual host's name, not escaped.</param>
  /// <param name="fixture">The fixture's name, as its other log lines give it.</param>
  /// <param name="log">Where a failure is written: the console unless given.</param>
  public static async Task DeleteAsync(HttpClient management, string virtualHost, string fixture, TextWriter? log = null) {
    ArgumentNullException.ThrowIfNull(management);
    var output = log ?? Console.Out;
    try {
      using var deleted = await management.DeleteAsync($"/api/vhosts/{Uri.EscapeDataString(virtualHost)}");
      if (!deleted.IsSuccessStatusCode && deleted.StatusCode != HttpStatusCode.NotFound) {
        await output.WriteLineAsync($"[{fixture}] Deleting virtual host {virtualHost} answered {(int)deleted.StatusCode}; it is left on the broker");
      }
    } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) {
      // The client's own timeout surfaces as TaskCanceledException, not HttpRequestException; no caller's token is passed.
      await output.WriteLineAsync($"[{fixture}] Deleting virtual host {virtualHost} failed ({ex.Message}); it is left on the broker");
    }
  }
}
