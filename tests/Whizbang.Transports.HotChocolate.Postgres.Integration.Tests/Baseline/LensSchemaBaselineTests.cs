// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The schema the generated lens fields build today, every lens's filter and sort input types included, pinned in
/// <c>Baseline/Schema/baseline.graphql</c> (#3166). The SQL provider has to build the same schema: a filter or sort field
/// that disappears, or an operation that changes, fails here.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<BaselineHost>(Shared = SharedType.PerTestSession)]
public sealed class LensSchemaBaselineTests(BaselineHost host) {
  /// <summary>The pinned schema's file, copied next to the test assembly.</summary>
  public static string PinnedPath => Path.Combine(AppContext.BaseDirectory, "Baseline", "Schema", "baseline.graphql");

  [Test]
  public async Task Schema_IsThePinnedBaselineAsync() {
    var actual = Normalize(host.Executor.Schema.ToString());
    var pinned = File.Exists(PinnedPath) ? Normalize(await File.ReadAllTextAsync(PinnedPath)) : "";

    await Assert.That(actual).IsEqualTo(pinned)
      .Because($"the schema changed; the schema built now is:\n-----BEGIN SDL-----\n{actual}\n-----END SDL-----");
  }

  /// <summary>Line endings and trailing whitespace only; everything else is part of the schema.</summary>
  public static string Normalize(string sdl) =>
    string.Join('\n', sdl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd())).Trim() + "\n";
}
