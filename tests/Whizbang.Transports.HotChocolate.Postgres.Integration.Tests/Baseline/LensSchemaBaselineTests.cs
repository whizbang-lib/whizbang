// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The schema the generated lens fields build on each engine, every lens's filter and sort input types included, pinned in
/// <c>Baseline/Schema/</c> (#3166): <c>baseline.graphql</c> on Entity Framework Core, <c>baseline.sql.graphql</c> on
/// Whizbang's SQL engine. The SQL engine's schema is the Entity Framework Core one with additions only: a filter or sort
/// field, an argument or a type that disappears fails here.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<EFCoreEngineBaselineHost, SqlEngineBaselineHost>(Shared = [SharedType.PerTestSession, SharedType.PerTestSession])]
public sealed class LensSchemaBaselineTests(EFCoreEngineBaselineHost efCore, SqlEngineBaselineHost sql) {
  /// <summary>A pinned schema's file, copied next to the test assembly.</summary>
  public static string PinnedPath(string file) => Path.Combine(AppContext.BaseDirectory, "Baseline", "Schema", file);

  [Test]
  public async Task TheEFCoreEngineSchema_IsThePinnedBaselineAsync() =>
    await _assertPinnedAsync(efCore, "baseline.graphql");

  [Test]
  public async Task TheSqlEngineSchema_IsThePinnedBaselineAsync() =>
    await _assertPinnedAsync(sql, "baseline.sql.graphql");

  [Test]
  public async Task TheSqlEngineSchema_OnlyAddsToTheEFCoreEngineSchemaAsync() {
    var ef = _members(efCore.Executor.Schema.ToString());
    var added = _members(sql.Executor.Schema.ToString());

    var missing = ef.Where(member => !added.Contains(member)).ToList();

    await Assert.That(missing).IsEmpty().Because("the SQL engine must offer every type, field and argument EF Core offers: " + string.Join(", ", missing));
  }

  private static async Task _assertPinnedAsync(BaselineHost host, string file) {
    var actual = Normalize(host.Executor.Schema.ToString());
    var path = PinnedPath(file);
    var pinned = File.Exists(path) ? Normalize(await File.ReadAllTextAsync(path)) : "";

    await Assert.That(actual).IsEqualTo(pinned)
      .Because($"the {host.Engine} schema changed; the schema built now is:\n-----BEGIN SDL-----\n{actual}\n-----END SDL-----");
  }

  // Each type with each of its fields, as "type.field: signature" lines: what a client can name.
  private static HashSet<string> _members(string sdl) {
    var members = new HashSet<string>(StringComparer.Ordinal);
    string? type = null;
    foreach (var raw in Normalize(sdl).Split('\n')) {
      var line = raw.Trim();
      if (line.StartsWith("type ", StringComparison.Ordinal) || line.StartsWith("input ", StringComparison.Ordinal)
          || line.StartsWith("enum ", StringComparison.Ordinal) || line.StartsWith("interface ", StringComparison.Ordinal)) {
        type = line.Split(' ')[1];
        members.Add(type);
      } else if (line == "}") {
        type = null;
      } else if (type is not null && line.Length > 0 && !line.StartsWith('"') && !line.StartsWith('@')) {
        members.Add(type + "." + line);
      }
    }
    return members;
  }

  /// <summary>Line endings and trailing whitespace only; everything else is part of the schema.</summary>
  public static string Normalize(string sdl) =>
    string.Join('\n', sdl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd())).Trim() + "\n";
}
