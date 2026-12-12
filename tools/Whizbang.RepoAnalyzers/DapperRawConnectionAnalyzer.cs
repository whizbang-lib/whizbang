// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Whizbang.RepoAnalyzers;

/// <summary>
/// WHIZ614: Dapper is handed an <c>NpgsqlConnection</c> itself. Dapper creates its commands from the connection it is
/// handed, and Npgsql's connection creates plain Npgsql commands, so every statement Dapper sends on it skips the
/// framework's command (<c>WhizbangNpgsqlCommand</c>): it is not attributed, and a pooled session another client left
/// read-only is not healed (#3019). Hand Dapper the framework's connection instead: <c>CoordinatorConnectionScope.Attributed</c>,
/// a connection from the Dapper driver's <c>PostgresConnectionFactory</c>, or one opened with <c>OpenForDapperAsync</c>.
/// </summary>
/// <remarks>
/// The drivers' banned-symbol list refuses every other way to make a command around the framework's, but it cannot see
/// this one: Dapper's methods take any <c>IDbConnection</c>, and what makes the call wrong is the connection's type at
/// the call site. A connection typed <c>IDbConnection</c> or <c>DbConnection</c> is not reported, since the framework's
/// connections are handed out as those types.
/// </remarks>
/// <tests>tests/Whizbang.RepoAnalyzers.Tests/DapperRawConnectionAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DapperRawConnectionAnalyzer : DiagnosticAnalyzer {
  /// <summary>WHIZ614: Error. Dapper is handed an <c>NpgsqlConnection</c>, so its commands skip the framework's.</summary>
  /// <docs>operations/diagnostics/whiz614</docs>
  /// <tests>tests/Whizbang.RepoAnalyzers.Tests/DapperRawConnectionAnalyzerTests.cs:AnExtensionCallOnAnNpgsqlConnection_ReportsAsync</tests>
  private static readonly DiagnosticDescriptor _rule = new(
    id: "WHIZ614",
    title: "Dapper is handed an NpgsqlConnection, so its commands skip the framework's command",
    messageFormat: "'{0}' hands Dapper an NpgsqlConnection, whose commands are neither attributed nor healed on a read-only pooled session; hand it the framework's connection (CoordinatorConnectionScope.Attributed, PostgresConnectionFactory, OpenForDapperAsync)",
    category: "Reliability",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Every statement the Postgres drivers send runs as the framework's command (#3019).");

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(start => {
      var sqlMapper = start.Compilation.GetTypeByMetadataName("Dapper.SqlMapper");
      var npgsqlConnection = start.Compilation.GetTypeByMetadataName("Npgsql.NpgsqlConnection");
      if (sqlMapper is null || npgsqlConnection is null) {
        return;
      }
      start.RegisterOperationAction(
        operation => _analyze(operation, sqlMapper, npgsqlConnection), OperationKind.Invocation);
    });
  }

  private static void _analyze(OperationAnalysisContext context, INamedTypeSymbol sqlMapper, INamedTypeSymbol npgsqlConnection) {
    var invocation = (IInvocationOperation)context.Operation;
    if (!SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, sqlMapper)
        || invocation.Arguments.Length == 0) {
      return;
    }
    var connection = invocation.Arguments[0].Value;
    while (connection is IConversionOperation conversion) {
      connection = conversion.Operand;
    }
    if (SymbolEqualityComparer.Default.Equals(connection.Type, npgsqlConnection)) {
      context.ReportDiagnostic(Diagnostic.Create(
        _rule, invocation.Syntax.GetLocation(), $"SqlMapper.{invocation.TargetMethod.Name}"));
    }
  }
}
