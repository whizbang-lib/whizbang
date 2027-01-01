// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Whizbang.RepoAnalyzers.Tests;

/// <summary>
/// WHIZ614: Dapper handed an <c>NpgsqlConnection</c> itself creates plain Npgsql commands, so its statements are neither
/// attributed nor healed on a pooled session another client left read-only (#3019). The framework's connections, handed
/// out as <c>IDbConnection</c> or <c>DbConnection</c>, are not reported.
/// </summary>
public class DapperRawConnectionAnalyzerTests {
  private const string RULE_ID = "WHIZ614";

  // Stand-ins with the real names: the rule finds Dapper and Npgsql by metadata name.
  private const string STUBS = """
    using Dapper;
    namespace Data { public interface IConnection { } public class BaseConnection : IConnection { } }
    namespace Npgsql { public sealed class NpgsqlConnection : Data.BaseConnection { } }
    namespace Dapper {
      public static class SqlMapper {
        public static int Execute(this Data.IConnection connection, string sql) => 0;
        public static int Settings() => 0;
      }
    }

    """;

  [Test]
  public async Task Descriptor_IsTheRepositoryRuleReportedAsAnErrorAsync() {
    var descriptor = new DapperRawConnectionAnalyzer().SupportedDiagnostics.Single();

    await Assert.That(descriptor.Id).IsEqualTo(RULE_ID);
    await Assert.That(descriptor.DefaultSeverity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(descriptor.IsEnabledByDefault).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task AnExtensionCallOnAnNpgsqlConnection_ReportsAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static int M(Npgsql.NpgsqlConnection connection) => Dapper.SqlMapper.Execute(connection, "SELECT 1") + M2(connection);
        static int M2(Npgsql.NpgsqlConnection connection) {
          return connection.Execute("SELECT 2");
        }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(2);
    await Assert.That(diagnostics[0].Id).IsEqualTo(RULE_ID);
    await Assert.That(diagnostics[0].GetMessage(CultureInfo.InvariantCulture)).Contains("SqlMapper.Execute");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task TheFrameworksConnection_HeldAsItsBaseType_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static int M(Data.IConnection connection, Data.BaseConnection other) =>
          connection.Execute("SELECT 1") + other.Execute("SELECT 2");
        static int Other(Npgsql.NpgsqlConnection connection) => connection.GetHashCode();
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task WithoutDapperOrNpgsql_NothingIsReportedAsync() {
    var diagnostics = await RepoAnalyzerTestHelper.GetDiagnosticsAsync<DapperRawConnectionAnalyzer>("""
      namespace Dapper { public static class SqlMapper { public static int Execute(this object c) => 0; } }
      static class C { static int M() => new object().Execute(); }
      """);

    await Assert.That(diagnostics).IsEmpty().Because("a compilation without Npgsql has nothing to report");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task WithoutDapper_NothingIsReportedAsync() {
    var diagnostics = await RepoAnalyzerTestHelper.GetDiagnosticsAsync<DapperRawConnectionAnalyzer>("""
      namespace Npgsql { public sealed class NpgsqlConnection { } }
      static class C { static int M(Npgsql.NpgsqlConnection c) => c.GetHashCode(); }
      """);

    await Assert.That(diagnostics).IsEmpty().Because("a compilation without Dapper has nothing to report");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ADapperMethodWithNoConnection_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C { static int M() => Dapper.SqlMapper.Settings(); }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task AnotherClassesMethod_IsNotDappersAsync() {
    var diagnostics = await _analyzeAsync("""
      static class Other { public static int Execute(Npgsql.NpgsqlConnection c) => 0; public static int None() => 0; }
      static class C {
        static int M(Npgsql.NpgsqlConnection connection) => Other.Execute(connection) + Other.None();
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  private static async Task<IReadOnlyList<Diagnostic>> _analyzeAsync(string body) {
    var source = STUBS + body;
    var compilationErrors = RepoAnalyzerTestHelper.CreateCompilation(source)
      .GetDiagnostics()
      .Where(d => d.Severity == DiagnosticSeverity.Error)
      .Select(d => d.ToString())
      .ToList();
    await Assert.That(compilationErrors).IsEmpty();

    return await RepoAnalyzerTestHelper.GetDiagnosticsAsync<DapperRawConnectionAnalyzer>(source);
  }
}
