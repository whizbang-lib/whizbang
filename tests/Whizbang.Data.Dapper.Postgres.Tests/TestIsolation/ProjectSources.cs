// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Dapper.Postgres.Tests.TestIsolation;

/// <summary>The project's own source files, read for the isolation guards that scan them.</summary>
internal static class ProjectSources {
  /// <summary>
  /// The project's directory. The build maps source paths (CallerFilePath reads "/_/..." in CI), so it is found from
  /// the test assembly's location instead: walk up to the repository root, then into this project's folder.
  /// </summary>
  internal static string ProjectDirectory() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      var candidate = Path.Combine(dir, "tests", "Whizbang.Data.Dapper.Postgres.Tests");
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core")) && Directory.Exists(candidate)) {
        return candidate;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate the whizbang repository root from AppContext.BaseDirectory");
  }

  /// <summary>
  /// Every source file of the project, by its path relative to the project, with '/' separators: build output and the
  /// generators' cache under <c>.whizbang</c> left out.
  /// </summary>
  internal static List<(string Path, string Text)> All() {
    var projectDirectory = ProjectDirectory();
    var separator = Path.DirectorySeparatorChar;
    return [.. Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
        && !path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
        && !path.Contains($"{separator}.whizbang{separator}", StringComparison.Ordinal))
      .Select(path => (Path.GetRelativePath(projectDirectory, path).Replace(separator, '/'), File.ReadAllText(path)))
      .OrderBy(source => source.Item1, StringComparer.Ordinal)];
  }
}
