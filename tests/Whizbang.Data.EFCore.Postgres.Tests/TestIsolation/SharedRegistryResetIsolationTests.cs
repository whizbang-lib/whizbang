// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestIsolation;

/// <summary>
/// A test that resets or clears one of the process-wide registries the database tests read (the model registrars,
/// the physical field and hydrator registries, the DbContext registration and initialization registries, the data
/// coalescers, the stream groups), or switches the containment mode every perspective query compiles under, runs
/// alone, under a <c>[NotInParallel]</c> with no key, so the change never overlaps a test that relies on what it
/// removes or switches (#1903, #2069).
/// </summary>
/// <remarks>
/// <para>
/// The GraphQL jsonb containment test failed in a full shard run and passed alone: a sibling under the shared key
/// had emptied the physical field registry, the test's own context build refills it through the model registrars,
/// and a registrar test under a different key had emptied those for the length of each of its tests. The query then
/// had no physical column to translate to and failed with an execution error in milliseconds.
/// </para>
/// <para>
/// Every database test reads these registries and, since #2069, runs in parallel, so no key is narrow enough: a key
/// only orders the tests that hold it. A test with no key runs after every other test has finished, one at a time,
/// which is the one placement that cannot overlap a reader.
/// </para>
/// </remarks>
[Category("Shard1")]
public partial class SharedRegistryResetIsolationTests {
  [GeneratedRegex(@"\b\w+(Registry|Coalescer|Hydrator|TestSeam)\.(ResetForTesting|Clear)\(|\bJsonbContainmentSwitch\.(Set|SetMode|Reset|ApplyRuntimeConfiguration)\(")]
  private static partial Regex _resetsARegistry();

  /// <summary>The attribute with no key, which TUnit runs after everything else and one test at a time.</summary>
  [GeneratedRegex(@"^\s*\[NotInParallel\]", RegexOptions.Multiline)]
  private static partial Regex _runsAlone();

  /// <summary>A test method, which makes a file a fixture rather than a helper fixtures call.</summary>
  [GeneratedRegex(@"^\s*\[Test\]", RegexOptions.Multiline)]
  private static partial Regex _declaresATest();

  /// <summary>The types a helper file declares, by which its callers name it.</summary>
  [GeneratedRegex(@"\b(?:class|record|struct)\s+(\w+)")]
  private static partial Regex _declaredType();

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

  [Test]
  public async Task EveryTestThatResetsASharedRegistry_RunsAloneAsync() {
    var projectDirectory = _projectDirectory();
    var all = Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .Select(path => (Path: path, Text: File.ReadAllText(path)))
      .ToList();
    var sources = all.Where(source => _resetsARegistry().IsMatch(source.Text)).ToList();

    await Assert.That(sources.Select(source => Path.GetFileName(source.Path)))
      .Contains("ModelRegistrationRegistryCoverageTests.cs")
      .Because("the scan must find the registrar reset that raced the GraphQL test, or it proves nothing");

    var offenders = sources
      .Where(source => !_runsAlone().IsMatch(source.Text) && !IsAHelperOnlyFixturesThatRunAloneCall(source, all))
      .Select(source => Path.GetRelativePath(projectDirectory, source.Path))
      .Order(StringComparer.Ordinal)
      .ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("these reset a registry the database tests read without running alone ([NotInParallel] with no key): "
        + string.Join(", ", offenders));
  }

  // Named through nameof so this file's own source does not read as a reset to the scan above.
  private const string RESET = $"{nameof(JsonbContainmentSwitch)}.SetMode(m);";
  private const string HELPER = "internal static class ModeHelper { static void Go() => " + RESET + " }";
  private const string ALONE_CALLER = "[NotInParallel]\npublic class A { [Test] public void T() => ModeHelper.Go(); }";
  private const string PARALLEL_CALLER = "public class B { [Test] public void T() => ModeHelper.Go(); }";

  [Test]
  public async Task AHelperThatResets_IsAllowedOnlyWhenEveryCallerRunsAloneAsync() {
    (string, string) helper = ("h.cs", HELPER);

    await Assert.That(IsAHelperOnlyFixturesThatRunAloneCall(helper, [helper, ("a.cs", ALONE_CALLER)])).IsTrue()
      .Because("every caller runs alone, so the reset only happens inside a test that runs alone");
    await Assert.That(IsAHelperOnlyFixturesThatRunAloneCall(helper, [helper, ("a.cs", ALONE_CALLER), ("b.cs", PARALLEL_CALLER)]))
      .IsFalse().Because("one caller runs in parallel, so the reset can overlap a reader");
    await Assert.That(IsAHelperOnlyFixturesThatRunAloneCall(helper, [helper])).IsFalse()
      .Because("a helper nothing calls proves nothing about where its reset runs");
    (string, string) fixture = ("f.cs", "public class F {\n  [Test]\n  public void T() => " + RESET + " }");
    await Assert.That(IsAHelperOnlyFixturesThatRunAloneCall(fixture, [fixture, ("a.cs", "[NotInParallel] class A { F f; }")]))
      .IsFalse().Because("a file that declares a test makes the reset itself and must run alone");
  }

  /// <summary>
  /// A file that declares no test but a helper fixtures call to make the reset, which is safe exactly when every file
  /// naming one of its types runs alone: the reset then only ever happens inside a test that runs alone. A helper no
  /// file calls is not exempt, nor is one a single fixture that runs in parallel calls.
  /// </summary>
  internal static bool IsAHelperOnlyFixturesThatRunAloneCall(
      (string Path, string Text) helper, IReadOnlyList<(string Path, string Text)> all) {
    if (_declaresATest().IsMatch(helper.Text)) {
      return false;
    }

    var types = _declaredType().Matches(helper.Text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
    var callers = all
      .Where(file => file.Path != helper.Path
        && types.Any(type => Regex.IsMatch(file.Text, $@"\b{Regex.Escape(type)}\b")))
      .ToList();
    return callers.Count > 0 && callers.All(file => _runsAlone().IsMatch(file.Text));
  }
}
