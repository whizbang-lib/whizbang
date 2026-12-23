// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Attributes;
using Whizbang.Core.Configuration;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Core.Security;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres.Querying;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Reads a perspective's rows for Whizbang's SQL engine on an Entity Framework Core service (#3166): on the connection
/// of a context from the pool, without Entity Framework's query pipeline, so it runs under native AOT. The caller's scope
/// is resolved here, as the lens resolves it, and enforced ahead of anything the request asks for.
/// </summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <typeparam name="TContext">The context the model is mapped in.</typeparam>
/// <param name="contexts">The context pool, the lens's own.</param>
/// <param name="table">The perspective's table, as the generated registration names it.</param>
/// <param name="scopeContextAccessor">The ambient caller.</param>
/// <param name="options">The service's options, for its default query scope.</param>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class EFCorePerspectiveQuerySource<TModel, TContext>(
    IDbContextFactory<TContext> contexts,
    string table,
    IScopeContextAccessor scopeContextAccessor,
    IOptions<WhizbangCoreOptions> options) : IPerspectiveQuerySource<TModel>
    where TModel : class
    where TContext : DbContext {
  /// <inheritdoc/>
  public async Task<PerspectiveQueryResult<TModel>> ReadAsync(
      PerspectiveQuery query, QueryScope? scope = null, bool includeTotalCount = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(query);
    var effective = scope ?? options.Value.DefaultQueryScope;
    var filters = QueryScopeMapper.ToScopeFilter(effective);
    QueryPredicate? scopePredicate = null;
    if (filters != ScopeFilters.None) {
      var caller = scopeContextAccessor.Current
        ?? throw new InvalidOperationException(
          $"Scope '{effective}' requires ambient scope context but IScopeContextAccessor.Current is null. " +
          "Ensure scope context middleware is configured.");
      scopePredicate = PerspectiveScopePredicate.From(ScopeFilterBuilder.Build(filters, caller));
    }

    await using var context = await contexts.CreateDbContextAsync(cancellationToken);
    // #2918: the rows this read materializes open their sealed members with the service's keys.
    ProtectedDocumentMembers.UseKeysOf(context);
    // The protected-member guard, against the service's default storage now that its keys are named (#2918).
    // #3186: a member whose rows are not settled in the form the service writes is guarded as sealed.
    query = PerspectiveProtectedQuery.Guard(typeof(TModel), query, EFCorePerspectiveQuerySourceParts.DefaultStorage(ProtectedDocuments.Current),
      conversions: EFCorePerspectiveQuerySourceParts.Conversions(ProtectedDocuments.Current));
    var connection = (NpgsqlConnection)context.Database.GetDbConnection();
    var opened = connection.State != ConnectionState.Open;
    if (opened) {
      await connection.OpenAsync(cancellationToken);
    }
    try {
      var request = new PerspectiveSqlRequest(
        typeof(TModel), _qualified(context), scopePredicate, PerspectiveRecordSet.Live, TableHasLives: false,
        ExpiresAfterSeconds: EFCorePerspectiveQuerySourceParts.ExpiresAfter(PerspectiveTtlRegistry.ResolveSeconds(typeof(TModel))), DateTime.UtcNow, query,
        SplitColumns: [], Database: connection.Database);
      return await PostgresPerspectiveQueryReader.ReadAsync<TModel>(
        connection, PostgresPerspectiveSqlDialect.Instance, request, PerspectiveDocumentSerialization.Options, includeTotalCount, cancellationToken);
    } finally {
      if (opened) {
        await connection.CloseAsync();
      }
    }
  }

  // The table as the context maps it, schema included, so a context outside the search path reads its own table.
  private string _qualified(DbContext context) {
    var entity = context.Model.FindEntityType(typeof(PerspectiveRow<TModel>));
    // The table the framework's SQL addresses (PerspectiveRowTables): for a row with a shared vector, the table under its
    // read view, the shared vector being read where it is (#2629).
    return EFCorePerspectiveQuerySourceParts.QualifiedTable(
      entity?.GetSchema(), entity is null ? null : PerspectiveRowTables.TableOf(entity), table);
  }
}

/// <summary>The parts of <see cref="EFCorePerspectiveQuerySource{TModel, TContext}"/> that depend only on how the context and the service are set up.</summary>
internal static class EFCorePerspectiveQuerySourceParts {
  /// <summary>The table as quoted SQL: its schema when the context maps one, its mapped name, else the registered name.</summary>
  internal static string QualifiedTable(string? schema, string? mapped, string table) {
    var name = mapped ?? table;
    return schema is null ? _quote(name) : _quote(schema) + "." + _quote(name);
  }

  /// <summary>How a protected member is stored when the service names no default: sealed.</summary>
  internal static ProtectedStorage DefaultStorage(ProtectedPayloadLeases? current) =>
    current?.DefaultProjectionStorage ?? ProtectedStorage.Ciphertext;

  /// <summary>The members not settled in the service's stored form (#3186), or none when the read runs outside a service.</summary>
  internal static ProtectedStorageConversions? Conversions(ProtectedPayloadLeases? current) => current?.Conversions;

  /// <summary>A model's time to live as the request takes it: none when the registry has none (a negative value).</summary>
  internal static int? ExpiresAfter(int ttlSeconds) => ttlSeconds >= 0 ? ttlSeconds : null;
  private static string _quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
