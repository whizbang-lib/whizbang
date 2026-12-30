// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.Tests.StorageChangeSaves;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3241 on a whole Dapper host, with nothing registered but Whizbang and the driver: the service's own handlers of a storage
/// change run from its inbox, after the save. The scenarios are shared with the EF Core driver
/// (<see cref="StorageChangeHandlingScenarios"/>).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#handlers-run-from-the-inbox</docs>
public class DapperStorageChangeHandlingTests : PostgresTestBase {
  private async Task<IHost> _hostAsync(CancellationToken cancellationToken) {
    // Another test fixture in this assembly declares DapperSharedVectorPerspective, whose DDL expects pgvector.
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.ExecuteAsync(new CommandDefinition("CREATE EXTENSION IF NOT EXISTS vector;", cancellationToken: cancellationToken));
    }
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Logging.ClearProviders();
    builder.Services.Configure<InboxDispatchWorkerOptions>(o => o.MaxInboxAttempts = StorageChangeHandlingScenarios.MAX_ATTEMPTS);
    builder.Services.AddWhizbang();
    builder.Services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    builder.Services.AddReceptors();
    builder.Services.AddWhizbangDispatcher();
    return builder.Build();
  }

  [Test]
  public async Task AHandler_RunsOnce_FromTheInboxAsync(CancellationToken cancellationToken) {
    using var host = await _hostAsync(cancellationToken);
    await StorageChangeHandlingScenarios.AHandler_RunsOnce_FromTheInboxAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AFailingHandler_IsRetriedAndDeadLettered_AloneAsync(CancellationToken cancellationToken) {
    using var host = await _hostAsync(cancellationToken);
    await StorageChangeHandlingScenarios.AFailingHandler_IsRetriedAndDeadLettered_AloneAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AServiceThatStoppedAfterTheSave_HandlesTheChangeWhenItStartsAsync(CancellationToken cancellationToken) {
    await using var noWorkers = DapperStorageChangeSaveTests.Services(ConnectionString);
    using var host = await _hostAsync(cancellationToken);
    await StorageChangeHandlingScenarios.AServiceThatStoppedAfterTheSave_HandlesTheChangeWhenItStartsAsync(noWorkers, host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task SeveralInstances_HandleEachChangeOnceAsync(CancellationToken cancellationToken) {
    using var first = await _hostAsync(cancellationToken);
    using var second = await _hostAsync(cancellationToken);
    await StorageChangeHandlingScenarios.SeveralInstances_HandleEachChangeOnceAsync([first, second], ConnectionString, cancellationToken);
  }
}
