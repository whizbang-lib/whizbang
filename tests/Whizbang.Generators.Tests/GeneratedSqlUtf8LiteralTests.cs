// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// No SQL the generators derive from a consumer's perspectives is emitted as an ordinary string literal.
/// </summary>
/// <remarks>
/// <para>
/// Every ordinary string literal in an assembly shares one user-string heap capped at 16,777,215 bytes; the build fails
/// with CS8103 past it. #1622 moved the migration set into UTF-8 literals, which the compiler keeps in the data section,
/// but each perspective's DDL was still emitted as ordinary literals, twice in every context's schema extensions (the
/// whole script, and the per-perspective entries) and twice more in <c>PerspectiveSchemas</c>. That text grows with every
/// perspective a consumer declares and every context that maps it, and the EF Core test assembly, sixteen contexts over
/// its perspectives beside its own SQL, went past the cap (the error points at whatever literal was emitted last, which
/// happened to be a migration's file name).
/// </para>
/// <para>
/// Asserted on the parsed syntax of every generated file, for a model whose column name marks its DDL: any ordinary
/// literal (regular, verbatim or raw) that carries a statement building that column fails, wherever a generator emits it.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/PerspectiveSchemaGenerator.cs</code-under-test>
/// <docs>operations/infrastructure/migrations</docs>
public class GeneratedSqlUtf8LiteralTests {
  private const string MARKER = "utf8_guard_marker";

  private const string MODEL = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record Happened : IEvent;

    public record MarkedModel {
      [StreamId]
      public Guid ThingId { get; init; }

      [PhysicalField(ColumnName = "utf8_guard_marker")]
      public string? Marked { get; init; }
    }

    public class MarkedPerspective : IPerspectiveFor<MarkedModel, Happened> {
      public MarkedModel Apply(MarkedModel currentData, Happened eventData) => currentData;
    }

    [WhizbangDbContext]
    public class MarkedDbContext : DbContext {
      public MarkedDbContext(DbContextOptions<MarkedDbContext> options) : base(options) { }
    }
    """;

  private const string DECODE = "global::System.Text.Encoding.UTF8.GetString";

  /// <summary>The EF Core driver's schema extensions carry the perspective DDL only as decoded UTF-8 literals.</summary>
  [Test]
  public async Task TheSchemaExtensions_CarryThePerspectiveDdlOnlyAsUtf8LiteralsAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);

    await _assertTheDdlIsOnlyInUtf8LiteralsAsync(result.GeneratedSources.Select(s => (s.HintName, s.SourceText.ToString())));
  }

  /// <summary>The perspective schema generator's <c>PerspectiveSchemas</c> carries the DDL only as UTF-8 literals.</summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task PerspectiveSchemas_CarryThePerspectiveDdlOnlyAsUtf8LiteralsAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(MODEL);

    await _assertTheDdlIsOnlyInUtf8LiteralsAsync(
      result.Results.SelectMany(r => r.GeneratedSources).Select(s => (s.HintName, s.SourceText.ToString())));
  }

  private static async Task _assertTheDdlIsOnlyInUtf8LiteralsAsync(IEnumerable<(string HintName, string Source)> generated) {
    var ordinary = new List<string>();
    var utf8 = 0;
    foreach (var (hintName, source) in generated) {
      var root = await CSharpSyntaxTree.ParseText(source).GetRootAsync();
      foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(_buildsTheMarkedColumn)) {
        if (literal.IsKind(SyntaxKind.StringLiteralExpression)) {
          ordinary.Add($"{hintName}: {_head(literal)}");
        } else if (literal.IsKind(SyntaxKind.Utf8StringLiteralExpression)
            && literal.Parent?.Parent?.Parent is InvocationExpressionSyntax decode
            && decode.Expression.ToString() == DECODE) {
          utf8++;
        }
      }
    }

    await Assert.That(ordinary).IsEmpty()
      .Because("SQL derived from a consumer's perspectives grows with them, so it has to stay out of the capped user-string "
        + "heap; emitted as ordinary literals:\n" + string.Join("\n", ordinary));
    await Assert.That(utf8).IsGreaterThan(0)
      .Because("the model's DDL is emitted, decoded from UTF-8 literals, so the check above read something");
  }

  // A literal whose value builds the marked column: a CREATE or ALTER statement naming it.
  private static bool _buildsTheMarkedColumn(LiteralExpressionSyntax literal) {
    if (!literal.IsKind(SyntaxKind.StringLiteralExpression) && !literal.IsKind(SyntaxKind.Utf8StringLiteralExpression)) {
      return false;
    }
    var value = literal.Token.ValueText;
    return value.Contains(MARKER, StringComparison.Ordinal)
      && (value.Contains("CREATE ", StringComparison.Ordinal) || value.Contains("ALTER ", StringComparison.Ordinal));
  }

  private static string _head(LiteralExpressionSyntax literal) {
    var text = literal.ToString();
    return text.Length > 80 ? text[..80] : text;
  }
}
