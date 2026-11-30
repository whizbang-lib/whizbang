// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// The host the stream-model integration tests compose: a real dispatcher over real PostgreSQL, the generated
/// perspective runners and receptors of this namespace, and no perspective worker, so a stored row never moves and every
/// read sees an event only through the fold.
/// </summary>
internal static class StreamModelHost {
  private const string OWNED_DOMAIN = "Whizbang.Data.EFCore.Postgres.Tests.StreamModels";

  public static ServiceProvider Compose(Func<WorkCoordinationDbContext> createDbContext, Action<IServiceCollection>? configure = null) {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(Guid.CreateVersion7(), "stream-model-svc", "stream-model-host", 1));
    services.AddSingleton(jsonOptions);
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddScoped(_ => createDbContext());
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
    configure?.Invoke(services);
    return services.BuildServiceProvider();
  }

  /// <summary>
  /// Runs the rest of the test as a caller of <paramref name="tenant"/>, as an authenticated request does: the dispatcher
  /// stamps the tenant on what it sends, and a stream model read applies it (#2674). Disposing restores no caller.
  /// </summary>
  public static IDisposable AsTenant(string tenant) {
    ScopeContextAccessor.CurrentContext = new ImmutableScopeContext(new SecurityExtraction {
      Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = tenant },
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = new Dictionary<string, string>(),
      Source = "StreamModelHost",
    }, shouldPropagate: true);
    return new CallerReset();
  }

  private sealed class CallerReset : IDisposable {
    public void Dispose() => ScopeContextAccessor.CurrentContext = null;
  }
}
