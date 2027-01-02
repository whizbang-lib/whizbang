// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Contracts.Tests;

/// <summary>The version files of <c>src/Whizbang.Contracts</c> and <c>src/Whizbang.Rules</c>, embedded by the csproj.</summary>
internal static class Resources {
  /// <summary>The lines of an embedded file that are neither empty nor a comment.</summary>
  public static async Task<List<string>> LinesAsync(string logicalName) {
    await using var stream = typeof(Resources).Assembly.GetManifestResourceStream(logicalName)
      ?? throw new InvalidOperationException($"{logicalName} is not embedded in the test assembly.");
    using var reader = new StreamReader(stream);
    return [.. (await reader.ReadToEndAsync()).Split('\n')
      .Select(l => l.TrimEnd('\r').Trim())
      .Where(l => l.Length > 0 && !l.StartsWith('#'))];
  }
}
