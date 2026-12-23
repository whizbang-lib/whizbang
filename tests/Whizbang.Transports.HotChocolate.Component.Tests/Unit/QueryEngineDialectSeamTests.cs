// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Path = System.IO.Path;

namespace Whizbang.Transports.HotChocolate.Component.Tests.Unit;

/// <summary>
/// The SQL dialect seam of Whizbang's query engine holds (#3166): the database-neutral parts of the engine (the query
/// model and the scope predicate in Whizbang.Core, the GraphQL translation in the transport) contain no PostgreSQL
/// syntax. A JSON operator, a cast, a paging clause or a PostgreSQL function written outside the dialect fails here, so a
/// second database can implement the dialect without untangling the engine.
/// </summary>
/// <remarks>Reads the source files, so it is a component test.</remarks>
public class QueryEngineDialectSeamTests {
  // The engine's database-neutral sources, relative to the repository root.
  private static readonly string[] _neutral = [
    "src/Whizbang.Core/Querying",
    "src/Whizbang.Transports.HotChocolate/Querying",
  ];

  // PostgreSQL syntax: JSON operators, casts, containment and array operators, paging, its text and vector functions.
  private static readonly string[] _postgres = [
    "->>", " -> ", "#>>", "::", "?|", "@>", "<@", "<=>", "<->", "<#>", "jsonb", "LIMIT ", "OFFSET ", "ILIKE", "strpos(",
    "ESCAPE '", "deleted_id", "COALESCE(", "::uuid", "unnest(",
  ];

  [Test]
  public async Task TheEnginesNeutralSources_ContainNoPostgreSqlSyntaxAsync() {
    var root = _repositoryRoot();
    var leaks = new List<string>();
    var scanned = 0;

    foreach (var folder in _neutral) {
      foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories)) {
        scanned++;
        var lineNumber = 0;
        foreach (var line in await File.ReadAllLinesAsync(file)) {
          lineNumber++;
          var code = _code(line);
          foreach (var token in _postgres.Where(token => code.Contains(token, StringComparison.Ordinal))) {
            leaks.Add($"{Path.GetRelativePath(root, file)}:{lineNumber}: '{token}'");
          }
        }
      }
    }

    await Assert.That(scanned).IsGreaterThan(0);
    await Assert.That(leaks).IsEmpty().Because("PostgreSQL syntax belongs in its dialect (Whizbang.Data.Postgres/Querying): " + string.Join("; ", leaks));
  }

  [Test]
  public async Task TheScan_FindsPostgreSqlSyntaxWhereItIsAsync() {
    // The scan itself, pointed at the dialect, must find what it looks for, or a clean result above proves nothing.
    var dialect = Path.Combine(_repositoryRoot(), "src/Whizbang.Data.Postgres/Querying/PostgresPerspectiveSqlDialect.cs");
    var code = string.Join('\n', (await File.ReadAllLinesAsync(dialect)).Select(_code));

    await Assert.That(_postgres.Count(token => code.Contains(token, StringComparison.Ordinal))).IsGreaterThan(5);
  }

  // A line without its comment, and without the C# alias qualifier global::, which is not PostgreSQL's cast.
  private static string _code(string line) {
    var trimmed = line.TrimStart();
    if (trimmed.StartsWith("//", StringComparison.Ordinal)) {
      return "";
    }
    return line.Replace("global::", "", StringComparison.Ordinal);
  }

  private static string _repositoryRoot() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Whizbang.slnx"))) {
      directory = directory.Parent;
    }
    return directory?.FullName ?? throw new InvalidOperationException("The repository root (Whizbang.slnx) was not found above the test assembly.");
  }
}
