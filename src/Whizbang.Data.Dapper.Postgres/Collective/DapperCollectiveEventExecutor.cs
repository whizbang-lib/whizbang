// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;

namespace Whizbang.Data.Dapper.Postgres.Collective;

/// <summary>
/// Dapper driver implementation of <see cref="ICollectiveEventExecutor"/>. Closes over
/// <typeparamref name="TModel"/> and the perspective table name at construction, casts the dispatched
/// session to an <see cref="IDbConnectionFactory"/>, and delegates to
/// <see cref="DapperCollectiveEventApplier{TModel}.ApplyAsync"/>. Register one per <c>TModel</c> in DI.
/// </summary>
/// <remarks>
/// The table name is supplied at registration because Dapper has no entity model to derive it from
/// (the EF executor reads it from <c>DbContext.Set&lt;PerspectiveRow&lt;TModel&gt;&gt;()</c>). Pass the
/// generated <c>wh_per_*</c> table name for the model.
/// </remarks>
/// <typeparam name="TModel">The perspective model this executor mutates.</typeparam>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:Executor_ReportsModelTypeAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:Executor_NonFactorySession_ThrowsArgumentAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:Executor_NullTableName_ThrowsAsync</tests>
public sealed class DapperCollectiveEventExecutor<TModel> : ICollectiveEventExecutor
    where TModel : class {
  private readonly string _tableName;
  private readonly IReadOnlyDictionary<Type, string> _siblingTables;
  private readonly CollectiveDefaults _options;
  private readonly ILogger? _logger;
  private readonly CollectiveApplyHookRegistry? _hookRegistry;

  /// <summary>Create the executor for <typeparamref name="TModel"/> targeting <paramref name="tableName"/>.</summary>
  /// <param name="tableName">The perspective table for the model (e.g. <c>wh_per_job</c>).</param>
  /// <param name="siblingTables">
  /// The <c>model → table</c> map used to resolve cross-perspective cohorts (<c>q.Of&lt;TOther&gt;()</c>).
  /// Pass an empty map when no handler references a sibling perspective.
  /// </param>
  /// <param name="options">Apply policy (batching + statement_timeout); DI supplies the resolved value.</param>
  /// <param name="logger">Optional logger for transient-retry warnings on the apply (parity with EF Core).</param>
  /// <param name="hookRegistry">Collective apply-hook registry; DI supplies it. Null falls back to framework
  /// defaults (the whizbang.timestamps stamping).</param>
  public DapperCollectiveEventExecutor(
      string tableName, IReadOnlyDictionary<Type, string> siblingTables, CollectiveDefaults? options = null,
      ILogger? logger = null, CollectiveApplyHookRegistry? hookRegistry = null) {
    ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
    ArgumentNullException.ThrowIfNull(siblingTables);
    _tableName = tableName;
    _siblingTables = siblingTables;
    _options = options ?? CollectiveDefaults.BuiltIn();
    _logger = logger;
    _hookRegistry = hookRegistry;
  }

  /// <inheritdoc />
  public Type ModelType => typeof(TModel);

  /// <inheritdoc />
  public Task<int> ApplyAsync(
      CollectiveApplyEntry entry,
      object handlerInstance,
      ICollectiveEvent evt,
      ICollectiveScopeResolver resolver,
      object dbContextOrSession,
      Guid collectiveEventId,
      Func<CancellationToken, ValueTask>? onBatchApplied = null,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(dbContextOrSession);

    if (dbContextOrSession is not IDbConnectionFactory connectionFactory) {
      throw new ArgumentException(
        $"DapperCollectiveEventExecutor<{TypeNameFormatter.ForLog(typeof(TModel))}> requires an IDbConnectionFactory but received '{TypeNameFormatter.DisplayName(dbContextOrSession.GetType())}'. The worker dispatch routed a Dapper executor at a non-Dapper session: driver registration is wrong.",
        nameof(dbContextOrSession));
    }

    return DapperCollectiveEventApplier<TModel>.ApplyAsync(
      entry, handlerInstance, evt, resolver, connectionFactory, _tableName, _siblingTables, _options,
      logger: _logger, hookRegistry: _hookRegistry, onBatchApplied: onBatchApplied,
      collectiveEventId: collectiveEventId, cancellationToken: cancellationToken);
  }
  /// <inheritdoc/>
  /// <remarks>Dapper renders against the table it was built with; the session is not needed.</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveApplyProgressTests.cs:TheRenderedFingerprints_EqualTheOnesTheApplyRecordedAsync</tests>
  public Task<CollectiveSpecFingerprints?> FingerprintAsync(
      CollectiveApplyEntry entry,
      object handlerInstance,
      ICollectiveEvent evt,
      ICollectiveScopeResolver resolver,
      object dbContextOrSession,
      CancellationToken cancellationToken = default) =>
    Task.FromResult<CollectiveSpecFingerprints?>(DapperCollectiveEventApplier<TModel>.Fingerprint(
      entry, handlerInstance, evt, resolver, _tableName, _siblingTables, _hookRegistry));
}
