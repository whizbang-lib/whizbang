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

    if (actual != pinned) {
      // The whole schema is written beside the test assembly, and the message leads with where it first differs: a test
      // runner shortens a long message, so the full schema alone in it can hide the difference.
      await File.WriteAllTextAsync(path + ".actual", actual);
    }
    await Assert.That(actual).IsEqualTo(pinned)
      .Because($"the {host.Engine} schema changed ({_firstDifference(pinned, actual)}); the full schema built now is in {path}.actual and here:"
        + $"\n-----BEGIN SDL-----\n{actual}\n-----END SDL-----");
  }

  // The first line where two schemas differ, with the pinned and the built text of it and a few lines around.
  private static string _firstDifference(string pinned, string actual) {
    var before = pinned.Split('\n');
    var after = actual.Split('\n');
    var at = 0;
    while (at < before.Length && at < after.Length && before[at] == after[at]) {
      at++;
    }
    string Around(string[] lines) => string.Join(" | ", lines.Skip(Math.Max(0, at - 2)).Take(6));
    return $"first difference at line {at + 1} of {before.Length} pinned and {after.Length} built; pinned: {Around(before)}; built: {Around(after)}";
  }

  // Each type with each of its fields and each field's arguments: what a client can name. An added argument adds a member;
  // it changes none.
  private static HashSet<string> _members(string sdl) => PinnedSchema.Members(sdl);

  /// <summary>The schema as pinned: parsed and printed again without descriptions (see <see cref="PinnedSchema"/>).</summary>
  public static string Normalize(string sdl) => PinnedSchema.Normalize(sdl);
}
