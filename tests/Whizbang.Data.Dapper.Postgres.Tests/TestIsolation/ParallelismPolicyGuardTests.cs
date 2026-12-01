// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.TestIsolation;

/// <summary>
/// This project's tests run in parallel by default, and a test that serializes says what it shares and why (#2725).
/// </summary>
/// <remarks>
/// <para>
/// Every class deriving from <see cref="PostgresTestBase"/> once ran one at a time under one key, <c>PostgreSQL</c>,
/// although each test creates a database of its own, and about thirty more classes carried the same key directly. The
/// Dapper leg became the slowest CI job and grew with every pull request. The key went; what the tests really share is
/// the container's capacity, and the project's parallel limit is sized to it.
/// </para>
/// <para>
/// These rules keep it that way, the same rules the EF Core project keeps (<c>ai-docs/efcore-test-parallelism.md</c>;
/// the Dapper classification is in <c>ai-docs/dapper-test-parallelism.md</c>): a new test is parallel unless it says
/// otherwise, and saying otherwise takes a reason on the attribute's line.
/// </para>
/// </remarks>
[Category("Integration")]
public partial class ParallelismPolicyGuardTests {
  /// <summary>The key every class once inherited from the base class.</summary>
  private const string RETIRED_KEY = "PostgreSQL";

  /// <summary>
  /// The connections one test may hold at its peak: its own connections, the hosts and workers it starts, and the
  /// admin connection that creates and drops its database. The EF Core project's budget, which was measured.
  /// </summary>
  internal const int CONNECTIONS_PER_TEST = 20;

  /// <summary>
  /// The test processes that share one container at once: two build-server slots on one server. A CI leg runs alone on
  /// its runner.
  /// </summary>
  internal const int PROCESSES_PER_CONTAINER = 2;

  /// <summary>Connections the server keeps for itself and for the setup of other test projects on the same machine.</summary>
  internal const int HEADROOM_CONNECTIONS = 100;

  /// <summary>A <c>[NotInParallel]</c> attribute, keyed or not, starting its line.</summary>
  [GeneratedRegex(@"^\s*\[NotInParallel\b[^\n]*$", RegexOptions.Multiline)]
  private static partial Regex _serializes();

  /// <summary>A line comment after the attribute with at least three words in it: the reason.</summary>
  [GeneratedRegex(@"\]\s*//\s*\S+\s+\S+\s+\S+")]
  private static partial Regex _saysWhy();

  /// <summary>A class declaration, capturing its indentation.</summary>
  [GeneratedRegex(@"^(?<indent>[ \t]*)(?:(?:public|internal|private|protected|sealed|partial|abstract|static)\s+)*class\s+\w+", RegexOptions.Multiline)]
  private static partial Regex _declaresAClass();

  [GeneratedRegex(@"\[assembly:\s*ParallelLimiter<PostgresContainerLimit>\]")]
  private static partial Regex _limitsTheAssembly();

  [Test]
  public async Task TheBaseClass_LeavesItsTestsParallelAsync() {
    var baseClass = ProjectSources.All().Single(source => source.Path == "PostgresTestBase.cs");

    await Assert.That(_serializes().IsMatch(baseClass.Text)).IsFalse()
      .Because("a key on the base class serializes every database test; a test that shares something says so itself");
  }

  [Test]
  public async Task NoTest_HoldsTheRetiredBlanketKeyAsync() {
    var holders = ProjectSources.All()
      .Where(source => _serializes().Matches(source.Text).Any(match => match.Value.Contains($"\"{RETIRED_KEY}\"", StringComparison.Ordinal)))
      .Select(source => source.Path)
      .ToList();

    await Assert.That(holders).IsEmpty()
      .Because($"the {RETIRED_KEY} key serialized tests that share nothing; name the resource a test shares instead: "
        + string.Join(", ", holders));
  }

  [Test]
  public async Task EverySerialization_SaysWhyOnItsLineAsync() {
    var serializing = ProjectSources.All().Where(source => _serializes().IsMatch(source.Text)).ToList();

    await Assert.That(serializing.Select(source => source.Path)).Contains("PostgresSchemaInitializerCoverageTests.cs")
      .Because("the scan must find a class that serializes, or an empty answer proves nothing");

    var unexplained = serializing
      .SelectMany(source => _serializes().Matches(source.Text)
        .Where(match => !_saysWhy().IsMatch(match.Value))
        .Select(match => $"{source.Path}: {match.Value.Trim()}"))
      .ToList();

    await Assert.That(unexplained).IsEmpty()
      .Because("a test that does not run in parallel says what it shares, as a comment on the attribute's line: "
        + string.Join(" | ", unexplained));
  }

  /// <summary>
  /// TUnit takes one <c>[NotInParallel]</c> per test, and a class's own attribute shadows its methods' ones: a method
  /// keyed under a keyed class runs with the class's keys only, whatever its own attribute says. A class that
  /// serializes therefore names every key its tests need on the class, and none of its methods carries its own.
  /// </summary>
  [Test]
  public async Task AClassThatSerializes_HasNoMethodThatSerializesOnItsOwnAsync() {
    var classesThatSerialize = ProjectSources.All()
      .SelectMany(source => _classesWithTheirOwnSerialization(source.Path, source.Text))
      .ToList();

    await Assert.That(classesThatSerialize.Select(c => c.Class))
      .Contains("Perspectives/DapperSplitPhysicalFieldReloadTests.cs:DapperSplitPhysicalFieldReloadTests")
      .Because("the scan must find a class that serializes, or an empty answer proves nothing");

    var shadowed = classesThatSerialize.Where(c => c.MethodSerializations > 0).Select(c => c.Class).ToList();

    await Assert.That(shadowed).IsEmpty()
      .Because("a method's [NotInParallel] under a class's [NotInParallel] is ignored; put every key on the class: "
        + string.Join(", ", shadowed));
  }

  /// <summary>
  /// Each class in the file whose own attributes include a <c>[NotInParallel]</c>, with how many attributes inside its
  /// body serialize.
  /// </summary>
  private static IEnumerable<(string Class, int MethodSerializations)> _classesWithTheirOwnSerialization(string path, string text) {
    var declarations = _declaresAClass().Matches(text).ToList();
    for (var i = 0; i < declarations.Count; i++) {
      var declaration = declarations[i];
      var lineStart = text.LastIndexOf('\n', Math.Max(declaration.Index - 1, 0)) + 1;
      var attributes = _attributesAbove(text, lineStart);
      if (!_serializes().IsMatch(attributes)) {
        continue;
      }
      // The class runs to the next class declared at its own depth or shallower, short of that class's own attributes
      // (a second class in the file carries its attributes above it); a nested class is part of it.
      var indent = declaration.Groups["indent"].Value.Length;
      var next = declarations.Skip(i + 1).FirstOrDefault(d => d.Groups["indent"].Value.Length <= indent);
      var end = next is null ? text.Length : _attributeBlockStart(text, text.LastIndexOf('\n', Math.Max(next.Index - 1, 0)) + 1);
      var body = text[declaration.Index..Math.Max(end, declaration.Index)];
      var name = declaration.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
      yield return ($"{path}:{name}", _serializes().Count(body));
    }
  }

  /// <summary>Where the attribute lines directly above a declaration begin (comments and blank lines among them included).</summary>
  private static int _attributeBlockStart(string text, int declarationLineStart) {
    var start = declarationLineStart;
    while (start > 0) {
      var previousStart = text.LastIndexOf('\n', Math.Max(start - 2, 0)) + 1;
      if (previousStart >= start) {
        break;
      }
      var line = text[previousStart..start].Trim();
      if (line.Length > 0 && !line.StartsWith('[') && !line.StartsWith("//", StringComparison.Ordinal)) {
        break;
      }
      start = previousStart;
    }
    return start;
  }

  /// <summary>The attribute lines directly above a declaration, skipping comments and blank lines.</summary>
  private static string _attributesAbove(string text, int declarationLineStart) {
    var lines = text[..declarationLineStart].Split('\n');
    var attributes = new List<string>();
    for (var i = lines.Length - 1; i >= 0; i--) {
      var line = lines[i].Trim();
      if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) {
        continue;
      }
      if (!line.StartsWith('[')) {
        break;
      }
      attributes.Add(lines[i]);
    }
    return string.Join('\n', attributes);
  }

  [Test]
  public async Task TheProject_RunsUnderTheContainerSizedLimitAsync() {
    var assemblyInfo = ProjectSources.All().Single(source => source.Path == "AssemblyInfo.cs");

    await Assert.That(_limitsTheAssembly().IsMatch(assemblyInfo.Text)).IsTrue()
      .Because("without the limit TUnit runs eight tests per processor, more than the one container has connections for");
    await Assert.That(new PostgresContainerLimit().Limit).IsEqualTo(PostgresContainerLimit.MAX_CONCURRENT_TESTS);
  }

  /// <summary>
  /// The container has the connections the limit needs: every process sharing it, each running its limit of tests at
  /// their peak, plus headroom.
  /// </summary>
  /// <remarks>
  /// The container is created once and reused across runs, so one made before the limit was sized (or by hand) is
  /// what a developer's machine actually has. This reads the server's own answer rather than the setting in source.
  /// </remarks>
  [Test]
  public async Task TheContainer_HasTheConnectionsTheLimitNeedsAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    await using var connection = new NpgsqlConnection(SharedPostgresContainer.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var show = new NpgsqlCommand("SHOW max_connections", connection);
    var maxConnections = int.Parse((string)(await show.ExecuteScalarAsync(cancellationToken))!, CultureInfo.InvariantCulture);

    var limit = new PostgresContainerLimit().Limit;
    var needed = (limit * CONNECTIONS_PER_TEST * PROCESSES_PER_CONTAINER) + HEADROOM_CONNECTIONS;
    await Assert.That(maxConnections).IsGreaterThanOrEqualTo(needed)
      .Because($"{PROCESSES_PER_CONTAINER} processes x {limit} tests x {CONNECTIONS_PER_TEST} connections + "
        + $"{HEADROOM_CONNECTIONS} headroom must fit max_connections; recreate the container "
        + "(docker rm -f whizbang-test-postgres) or lower the limit");
  }
}
