// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Data.EFCore.Postgres.Perspectives;

#pragma warning disable EF1001 // Internal EF Core API usage: the query compiler is the one point every query passes before its parameters are extracted

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Entity Framework's query compiler with the protected query guard and hashed-lookup rewrite in front of parameter
/// extraction (#2918): every query a Whizbang context runs, sync, async or compiled, passes here, so no lens entry point can
/// bypass the guard, and the rewritten hash call is evaluated on the client as a parameter. Registered by the Whizbang
/// options extension that every generated perspective context carries.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#refused-queries</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedQueryRewriterTests.cs</tests>
public sealed partial class ProtectedQueryCompiler(
    IQueryContextFactory queryContextFactory,
    ICompiledQueryCache compiledQueryCache,
    ICompiledQueryCacheKeyGenerator compiledQueryCacheKeyGenerator,
    IDatabase database,
    IDiagnosticsLogger<DbLoggerCategory.Query> logger,
    ICurrentDbContext currentContext,
    IEvaluatableExpressionFilter evaluatableExpressionFilter,
    IModel model)
    : QueryCompiler(queryContextFactory, compiledQueryCache, compiledQueryCacheKeyGenerator, database, logger, currentContext,
      evaluatableExpressionFilter, model) {
  private readonly ICurrentDbContext _context = currentContext;

  /// <summary>
  /// The query as parameter extraction must see it: the service's keys named for the flow that runs it, and the protected
  /// query guard and hashed-lookup rewrite applied. Each Entity Framework Core line's <c>ExtractParameters</c> override
  /// calls this (EntityFrameworkCoreLines/EFCore10 and EFCore11, #3167): EF Core 11 dropped its
  /// <c>generateContextAccessors</c> parameter, so the override's signature is the line's own.
  /// </summary>
  private Expression _protect(Expression query) {
    // The flow that runs a query names the service's keys, not only the flow that took it from a lens: a GraphQL server
    // takes a lens's query in its resolver and runs it in the middleware around it, whose flow the resolver's never reaches.
    ProtectedDocumentMembers.UseKeysOf(_context.Context);
    return ProtectedQueryRewriter.Rewrite(query, ProtectedDocuments.Current?.DefaultProjectionStorage ?? ProtectedStorage.Ciphertext,
      ProtectedDocuments.Current?.Conversions);
  }
}
