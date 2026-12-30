// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

#pragma warning disable EF1001 // Internal EF Core API usage: the query compiler is the one point every query passes before its parameters are extracted

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>The EF Core 10 line's parameter extraction (#3167): <c>QueryCompiler.ExtractParameters</c> as EF Core 10 declares it.</summary>
public sealed partial class ProtectedQueryCompiler {
  /// <inheritdoc/>
  public override Expression ExtractParameters(
      Expression query,
      Dictionary<string, object?> parameters,
      IDiagnosticsLogger<DbLoggerCategory.Query> logger,
      bool compiledQuery = false,
      bool generateContextAccessors = false) =>
    base.ExtractParameters(_protect(query), parameters, logger, compiledQuery, generateContextAccessors);
}
