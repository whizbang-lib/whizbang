// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Component.Tests.Testing;

/// <summary>
/// Hot Chocolate cancels a request after 30 seconds by default. On a loaded build server a first request, which builds
/// the schema and the Entity Framework model, can take longer, so a test that asserts something else fails with
/// "The request exceeded the configured timeout". Every GraphQL host a test builds therefore lifts that limit right
/// where it registers GraphQL, with <c>WithoutRequestTimeLimit()</c>, and this scan finds one that does not.
/// </summary>
[Category("Testing")]
public partial class GraphQLTestHostSourceGuardTests {
  private const string SELF = "tests/Whizbang.Core.Component.Tests/Testing/GraphQLTestHostSourceGuardTests.cs";

  private static readonly string _repoRoot = _findRepoRoot();

  [GeneratedRegex(@"\.\s*AddGraphQL(?:Server)?\s*\([^()]*\)(?<lifted>\s*\.\s*WithoutRequestTimeLimit\s*\(\s*\))?")]
  private static partial Regex _registration();

  [Test]
  public async Task EveryGraphQLHostATestBuilds_LiftsTheRequestTimeLimitAsync() {
    var sources = _writtenSources(new DirectoryInfo(Path.Combine(_repoRoot, "tests")))
      .Select(f => (Path: Path.GetRelativePath(_repoRoot, f).Replace('\\', '/'), Code: File.ReadAllText(f)))
      .Where(s => s.Path != SELF)
      .ToList();

    await Assert.That(sources.Any(s => _registration().IsMatch(s.Code))).IsTrue()
      .Because("the scan must see the GraphQL hosts of the test projects, or it is not reading the source tree");
    var offenders = sources.SelectMany(s => Unlifted(s.Path, s.Code)).ToList();
    await Assert.That(offenders).IsEmpty()
      .Because("a GraphQL host in a test calls WithoutRequestTimeLimit() right after AddGraphQL: " + string.Join("; ", offenders));
  }

  [Test]
  [Arguments("services.AddGraphQL();")]
  [Arguments("services.AddGraphQL().AddQueryType<Query>();")]
  [Arguments("services.AddGraphQLServer().AddWhizbangLenses().WithoutRequestTimeLimit();")]
  [Arguments("services.AddGraphQL(\"first\");")]
  public async Task TheScan_FindsAHostThatKeepsTheLimitAsync(string line) =>
    await Assert.That(Unlifted("tests/x.cs", "class X {\n  " + line + "\n}\n")).IsEquivalentTo(["tests/x.cs:2"]);

  [Test]
  [Arguments("services.AddGraphQL().WithoutRequestTimeLimit().AddQueryType<Query>();")]
  [Arguments("services\n  .AddGraphQLServer()\n  .WithoutRequestTimeLimit();")]
  [Arguments("// services.AddGraphQL()")]
  public async Task TheScan_AcceptsALiftedHostAndACommentAsync(string line) =>
    await Assert.That(Unlifted("tests/x.cs", line)).IsEmpty();

  /// <summary>The registrations in <paramref name="code"/> that keep the default limit, as <c>path:line</c>.</summary>
  public static IReadOnlyList<string> Unlifted(string path, string code) =>
    [.. _registration().Matches(code)
      .Where(m => !m.Groups["lifted"].Success && !_isInComment(code, m.Index))
      .Select(m => $"{path}:{code.AsSpan(0, m.Index).Count('\n') + 1}")];

  /// <summary>
  /// The C# files people write. A build's folders are never entered: generated code copies this file's own examples, and
  /// reading all of it takes minutes.
  /// </summary>
  private static IEnumerable<string> _writtenSources(DirectoryInfo directory) =>
    directory.EnumerateFiles("*.cs").Select(f => f.FullName)
      .Concat(directory.EnumerateDirectories()
        .Where(d => d.Name is not ("bin" or "obj" or "TestResults") && !d.Name.StartsWith('.'))
        .SelectMany(_writtenSources));

  private static bool _isInComment(string code, int index) {
    var lineStart = code.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
    return code[lineStart..index].Contains("//", StringComparison.Ordinal);
  }

  private static string _findRepoRoot() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Whizbang.slnx"))) {
      directory = directory.Parent;
    }
    return directory?.FullName ?? throw new InvalidOperationException("Whizbang.slnx was not found above the test output");
  }
}
