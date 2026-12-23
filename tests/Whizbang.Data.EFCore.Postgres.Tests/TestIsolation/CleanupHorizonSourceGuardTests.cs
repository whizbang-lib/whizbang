// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// Every test file whose SQL reads the server's cleanup horizon refuses any server but the cleanup-horizon server
/// (#3257), so a wait written by hand, outside <see cref="TableBloat"/>, cannot bring back the dependency on what every
/// other test on the shared container is doing.
/// </summary>
/// <remarks>
/// The horizon is read as <c>pg_snapshot_xmin(...)</c> (or its older name, <c>txid_snapshot_xmin(...)</c>). A file
/// that reads it calls <c>CleanupHorizonServer.RefuseAnyOtherServerAsync</c> before it waits, which throws on any other
/// server. Comments are not code, so a doc comment that names the function is not a read.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/CleanupHorizonServer.cs</code-under-test>
[Category("Shard5")]
public partial class CleanupHorizonSourceGuardTests {
  /// <summary>
  /// Files that read the horizon without the refusal, on purpose, relative to the project and in ordinal order. The list
  /// only shrinks.
  /// </summary>
  private static readonly string[] _readTheSharedHorizonOnPurpose = [
    // Shows the cause: reads the shared container's horizon while a transaction holds it, and never waits on it.
    "TestIsolation/CleanupHorizonServerTests.cs",
  ];

  [GeneratedRegex(@"\b(pg|txid)_snapshot_xmin\(")]
  private static partial Regex _readsTheHorizon();

  [GeneratedRegex(@"\bCleanupHorizonServer\.RefuseAnyOtherServerAsync\(")]
  private static partial Regex _refusesAnyOtherServer();

  // The build maps source paths (CallerFilePath reads "/_/..." in CI), so the project is found from the test
  // assembly's location instead: walk up to the repository root, then into this project's folder.
  private static string _projectDirectory() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      var candidate = Path.Combine(dir, "tests", "Whizbang.Data.EFCore.Postgres.Tests");
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core")) && Directory.Exists(candidate)) {
        return candidate;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate the whizbang repository root from AppContext.BaseDirectory");
  }

  /// <summary>A file's text without its comment lines, so only code is scanned.</summary>
  private static string _code(string path) => string.Join('\n', File.ReadLines(path)
    .Where(static line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

  /// <summary>The files whose code reads the horizon, each with whether it calls the refusal.</summary>
  private static List<(string Path, bool Refuses)> _horizonReaders() {
    var projectDirectory = _projectDirectory();
    var separator = Path.DirectorySeparatorChar;
    return [.. Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
        && !path.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
      .Select(path => (Path: Path.GetRelativePath(projectDirectory, path).Replace(separator, '/'), Code: _code(path)))
      .Where(source => _readsTheHorizon().IsMatch(source.Code))
      .Select(source => (source.Path, _refusesAnyOtherServer().IsMatch(source.Code)))
      .OrderBy(source => source.Path, StringComparer.Ordinal)];
  }

  [Test]
  public async Task EveryFileThatReadsTheCleanupHorizon_RefusesAnyOtherServerAsync() {
    var readers = _horizonReaders();

    await Assert.That(readers.Select(r => r.Path)).Contains("TableBloat.cs")
      .Because("the scan must find the horizon wait every bloat test uses, or an empty answer proves nothing");

    var offenders = readers.Where(r => !r.Refuses).Select(r => r.Path).Except(_readTheSharedHorizonOnPurpose, StringComparer.Ordinal).ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("these read the server's cleanup horizon without refusing the shared container, where any other test's "
        + "transaction holds it back; call CleanupHorizonServer.RefuseAnyOtherServerAsync before waiting, and run the "
        + $"class on the cleanup-horizon server (UsesTheCleanupHorizonServer): {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task TheListOfFilesReadingTheSharedHorizon_OnlyShrinksAsync() {
    var unrefused = _horizonReaders().Where(r => !r.Refuses).Select(r => r.Path).ToList();

    var moved = _readTheSharedHorizonOnPurpose.Except(unrefused, StringComparer.Ordinal).ToList();
    await Assert.That(moved).IsEmpty()
      .Because($"these no longer read the horizon without the refusal, so take them off the list: {string.Join(", ", moved)}");
  }
}
