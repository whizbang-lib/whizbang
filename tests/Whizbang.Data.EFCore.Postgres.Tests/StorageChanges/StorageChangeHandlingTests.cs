// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Routing;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.Tests.StorageChangeSaves;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.StorageChanges;

/// <summary>
/// #3241 on a whole EF Core host: the service's own handlers of a storage change run from its inbox, after the save. The
/// scenarios are shared with the Dapper driver (<see cref="StorageChangeHandlingScenarios"/>); the transport ones are here.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#handlers-run-from-the-inbox</docs>
[Category("Shard2")]
public class StorageChangeHandlingTests : EFCoreTestBase {
  private enum Wire { None, NoOtherSubscriber, ComesBack }

  private IHost _host(Wire wire = Wire.None) {
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = ConnectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    builder.Services.Configure<InboxDispatchWorkerOptions>(o => o.MaxInboxAttempts = StorageChangeHandlingScenarios.MAX_ATTEMPTS);
    if (wire != Wire.None) {
      builder.Services.AddDrainingInMemoryOutbox();
    }
    var whizbang = builder.Services.AddWhizbang();
    if (wire == Wire.ComesBack) {
      _ = whizbang.WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      }).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres.AddTransportConsumer();
    } else {
      _ = whizbang.WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    }
    builder.Services.AddReceptors();
    builder.Services.AddWhizbangDispatcher();
    return builder.Build();
  }

  [Test]
  public async Task AHandler_RunsOnce_FromTheInbox_WithNoTransportAsync(CancellationToken cancellationToken) {
    using var host = _host();
    await StorageChangeHandlingScenarios.AHandler_RunsOnce_FromTheInboxAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AHandler_RunsOnce_FromTheInbox_WhenNoOtherServiceSubscribesAsync(CancellationToken cancellationToken) {
    using var host = _host(Wire.NoOtherSubscriber);
    await StorageChangeHandlingScenarios.AHandler_RunsOnce_FromTheInboxAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AnEventThatComesBackFromTheTransport_IsNotHandledAgainAsync(CancellationToken cancellationToken) {
    using var host = _host(Wire.ComesBack);
    await StorageChangeHandlingScenarios.AnEventThatComesBackFromTheTransport_IsNotHandledAgainAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AFailingHandler_IsRetriedAndDeadLettered_AloneAsync(CancellationToken cancellationToken) {
    using var host = _host();
    await StorageChangeHandlingScenarios.AFailingHandler_IsRetriedAndDeadLettered_AloneAsync(host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task ARowQueuedWithAFailingOne_IsHandledBeforeItsRetryAsync(CancellationToken cancellationToken) {
    await using var noWorkers = StorageChangeSaveTests.Services(CreateDbContext, ConnectionString);
    using var host = _host();
    await StorageChangeHandlingScenarios.ARowQueuedWithAFailingOne_IsHandledBeforeItsRetryAsync(noWorkers, host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task AServiceThatStoppedAfterTheSave_HandlesTheChangeWhenItStartsAsync(CancellationToken cancellationToken) {
    await using var noWorkers = StorageChangeSaveTests.Services(CreateDbContext, ConnectionString);
    using var host = _host();
    await StorageChangeHandlingScenarios.AServiceThatStoppedAfterTheSave_HandlesTheChangeWhenItStartsAsync(noWorkers, host, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task SeveralInstances_HandleEachChangeOnceAsync(CancellationToken cancellationToken) {
    using var first = _host();
    using var second = _host();
    await StorageChangeHandlingScenarios.SeveralInstances_HandleEachChangeOnceAsync([first, second], ConnectionString, cancellationToken);
  }
}
