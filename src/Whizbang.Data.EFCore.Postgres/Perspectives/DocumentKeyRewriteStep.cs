// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Carries the document-key rewrite (<see cref="DocumentKeyRewrite"/>) on from where startup left it, a slice per
/// maintenance cycle, until every table is settled (#3139).
/// </summary>
/// <remarks>
/// Startup runs one slice within its budget; a table larger than that is finished here, from the key the journal
/// recorded, each batch under the rewrite's own lock (<see cref="BatchedRewriteLockKey"/>). It waits while an instance of
/// another release is live (<see cref="DocumentKeyRewrite.FleetHold"/>), so nothing writes the serializer's key behind
/// a settled table. A context whose model is not aligned has nothing to move and is settled at once. Once every table is settled the step remembers it for the process: the model, and so the tables, do
/// not change while it runs.
/// </remarks>
/// <param name="dbContextType">The DbContext whose perspectives the step converts.</param>
/// <param name="logger">Optional logger.</param>
/// <param name="timeProvider">The clock the slice's budget is measured on.</param>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyRewriteIntegrationTests.cs:TheMaintenanceStep_FinishesWhatStartupLeft_ThenDoesNothingAsync</tests>
public sealed class DocumentKeyRewriteStep(
    Type dbContextType,
    ILogger<DocumentKeyRewriteStep>? logger = null,
    TimeProvider? timeProvider = null) : IMaintenanceStep {
  /// <summary>The step's name in logs.</summary>
  public const string STEP_NAME = "document-key-rewrite";

  /// <summary>The context types whose tables are all settled in this process.</summary>
  private static readonly ConcurrentDictionary<Type, bool> _settled = new();

  private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
  private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

  /// <inheritdoc />
  public string Name => STEP_NAME;

  /// <summary>The DbContext whose perspectives the step converts.</summary>
  public Type DbContextType { get; } = dbContextType ?? throw new ArgumentNullException(nameof(dbContextType));

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _settled.ContainsKey(DbContextType) ? Task.CompletedTask : _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    var context = (DbContext)services.GetRequiredService(DbContextType);
    var schema = context.Model.FindEntityType(typeof(OutboxRecord))?.GetSchema();
    schema = string.IsNullOrWhiteSpace(schema) ? "public" : schema;
    var rewrites = DocumentKeyRewrite.ForModel(context.Model, schema).Select(t => (t.Name, t.Sql)).ToList();
    if (rewrites.Count == 0) {
      _settled.TryAdd(DbContextType, true);
      return;
    }

    var (connectionString, open) = RewriteConnection.For(services, DbContextType, context);
    var libraryVersion = services.GetService<ILibraryVersionProvider>()?.LibraryVersion;
    var applier = libraryVersion is null
      ? null
      : new StoredFormApplier(libraryVersion, SchemaLedgerVersion.ApplicationVersionOf(services) ?? SchemaLedgerVersion.UNKNOWN);

    var run = await BatchedRewriteRunner.RunAsync(
      new BatchedRewriteRequest(
        open, schema, BatchedRewriteLockKey.Compute(schema), rewrites, SchemaCommandTimeout.Resolve(connectionString)),
      BatchedRewriteBudget.ForMaintenance,
      DocumentKeyRewrite.FleetHold(services, schema),
      applier,
      _timeProvider,
      _logger,
      cancellationToken).ConfigureAwait(false);

    if (run.Outcome == BatchedRewriteOutcome.Settled) {
      _settled.TryAdd(DbContextType, true);
    }
  }
}
