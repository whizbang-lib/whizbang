// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// The compiled-query cache keyed by the containment mode as well, for a fixture that compiles the same query under more
/// than one mode.
/// </summary>
/// <remarks>
/// <para>
/// The mode is read when a query is compiled, and Entity Framework keeps a compiled query by its expression and its
/// model, in a cache its internal service provider owns. Two option sets that differ by nothing the provider tells
/// apart (<c>UseWhizbangFunctions</c> already registers the postprocessor <c>UseWhizbangContainmentReshape</c> does) share
/// that cache, and so does one option set used under two modes. A query compiled under the first mode a fixture selects
/// is then served unchanged under the next, and that case asserts the first mechanism's SQL.
/// </para>
/// <para>
/// With the mode in the key, each mode compiles its own query, including on a context created before the mode was
/// selected. <see cref="QueryCompilationCounter"/> is the proof each fixture carries that it does. The key is the
/// relational one: the provider's adds only its null-ordering option, which these fixtures leave at its default.
/// </para>
/// </remarks>
internal sealed class CompiledQueryPerContainmentMode(
    CompiledQueryCacheKeyGeneratorDependencies dependencies,
    RelationalCompiledQueryCacheKeyGeneratorDependencies relationalDependencies)
    : RelationalCompiledQueryCacheKeyGenerator(dependencies, relationalDependencies) {
  /// <inheritdoc />
#pragma warning disable S2306 // The base method's parameter name, which an override keeps (CA1725).
  public override object GenerateCacheKey(Expression query, bool async) =>
    (GenerateCacheKeyCore(query, async), JsonbContainmentSwitch.Mode);
#pragma warning restore S2306
}

/// <summary>Counts the queries a context compiles, rather than serves from the compiled-query cache.</summary>
internal sealed class QueryCompilationCounter : IQueryExpressionInterceptor {
  private int _count;

  /// <summary>How many queries were compiled.</summary>
  public int Count => Volatile.Read(ref _count);

  /// <inheritdoc />
  public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) {
    Interlocked.Increment(ref _count);
    return queryExpression;
  }
}

/// <summary>The proof a mode-switching fixture carries that each mode compiles its own query.</summary>
internal static class ContainmentModeIsolationAssert {
  /// <summary>
  /// Compiles one query under each mode in turn and asserts each compilation was a real one, not a query another mode
  /// compiled served from the cache.
  /// </summary>
  /// <param name="counter">The fixture's counter, registered on the options <paramref name="compile"/> uses.</param>
  /// <param name="compile">Compiles, under the mode it is given, a query no other test of the fixture compiles, and returns its SQL.</param>
  /// <param name="modes">The modes the fixture compiles queries under.</param>
  /// <param name="fixture">The calling fixture's file, named in a failure.</param>
  internal static async Task EachModeCompilesItsOwnQueryAsync(
      QueryCompilationCounter counter, Func<ContainmentMode, string> compile, ContainmentMode[] modes,
      [CallerFilePath] string fixture = "") {
    try {
      foreach (var mode in modes) {
        JsonbContainmentSwitch.SetMode(mode);
        var before = counter.Count;

        var sql = compile(mode);

        await Assert.That(counter.Count - before).IsEqualTo(1)
          .Because($"{Path.GetFileNameWithoutExtension(fixture)} compiled the query under {mode}, rather than serving "
            + $"another mode's compilation: {sql}");
      }
    } finally {
      JsonbContainmentSwitch.Reset();
    }
  }
}
