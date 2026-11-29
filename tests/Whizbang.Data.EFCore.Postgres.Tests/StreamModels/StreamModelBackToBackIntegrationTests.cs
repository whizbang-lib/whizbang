// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// The issue's scenario end to end (#2640), against real PostgreSQL: command receptors that enforce a limit on a
/// stream's rows read the stream through IStreamModel, and commands are sent back to back through the dispatcher with no
/// wait between them. No perspective worker runs, so the stored row never moves: every check sees the earlier commands'
/// events only because the read folds them from the event store. That is the strongest form of "the perspective has not
/// applied them yet", and it is deterministic by construction.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamModelBackToBackIntegrationTests : EFCoreTestBase {
  private const string OWNED_DOMAIN = "Whizbang.Data.EFCore.Postgres.Tests.StreamModels";

  [Test]
  public async Task RemoveRowThenAddRow_SentBackToBackAtTheLimit_BothSucceedAsync() {
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;

    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "b" });
    await dispatcher.SendAsync(new RemoveRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "c" });

    await using var scope = provider.CreateAsyncScope();
    var stored = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RowList>>().GetByStreamIdAsync(listId);
    await Assert.That(stored).IsNull()
      .Because("no perspective worker runs: the row the perspective writes was never written, so only the fold saw the events");
    var folded = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    await Assert.That(folded!.Rows).IsEquivalentTo(["b", "c"]);
  }

  [Test]
  public async Task AnAddPastTheLimit_SentRightAfterTheAddsThatReachedIt_IsRefusedAsync() {
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "b" });

    var refused = await Assert.ThrowsAsync<InvalidOperationException>(
      async () => await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "c" }));

    await Assert.That(refused!.Message).Contains("already holds");
  }

  [Test]
  public async Task AnUpdateOfARowAddedRightBefore_SeesTheRowAsync() {
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;

    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new RemoveRow { ListId = listId, Row = "a" });

    await using var scope = provider.CreateAsyncScope();
    var folded = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    await Assert.That(folded!.Rows).IsEmpty();
  }

  private ServiceProvider _compose() {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(Guid.CreateVersion7(), "stream-model-svc", "stream-model-host", 1));
    services.AddSingleton(jsonOptions);
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddScoped(_ => CreateDbContext());
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IEventStore>(sp => new EFCoreEventStore<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IWorkCoordinatorStrategy>(sp =>
      new ScopedWorkCoordinatorStrategy(
        coordinator: sp.GetRequiredService<IWorkCoordinator>(),
        instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
        workChannelWriter: null,
        options: new WorkCoordinatorOptions { LeaseSeconds = 30, AbandonStaleInstanceThresholdSeconds = 300, PartitionCount = 4 },
        logger: sp.GetRequiredService<ILogger<ScopedWorkCoordinatorStrategy>>(),
        inboxChannelWriter: new InboxChannelWriter(), detachedWork: new DetachedLifecycleWork()));
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    services.AddSingleton<ILifecycleCoordinator, LifecycleCoordinator>();
    services.Configure<RoutingOptions>(options => options.OwnDomains(OWNED_DOMAIN));
    services.AddOptions<Whizbang.Core.Configuration.WhizbangCoreOptions>();
    services.AddPerspectiveRunners();
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(WorkCoordinationDbContext), typeof(RowList), "wh_per_row_list", new PostgresUpsertStrategy());
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services.AddWhizbangLifecycleMessageDeserializer();
    services.AddWhizbangMessageSecurity();
    services.AddMetrics();
    return services.BuildServiceProvider();
  }
}
