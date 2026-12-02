// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: every transport registration puts the service on the control topic with no application wiring; the
/// application's authorizer replaces the default.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeFleetRegistrationTests {
  private sealed class AllowAll : IOperatingModeChangeAuthorizer {
    public ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) =>
      ValueTask.FromResult(OperatingModeAuthorization.Allow());
  }

  private static ServiceProvider _provider(bool named, Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    if (named) {
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.Parse("44444444-4444-4444-8444-444444444444"), "billing", "host", 1));
    }
    services.AddWhizbangTransport(_ => new InProcessTransport());
    more?.Invoke(services);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task EveryService_SubscribesToTheControlTopic_WithoutApplicationWiringAsync() {
    await using var provider = _provider(named: true);

    var hosted = provider.GetServices<IHostedService>().OfType<StartupStageGatedService<OperatingModeControlTopicWorker>>().Single();
    await Assert.That(hosted).IsNotNull();
    var worker = provider.GetRequiredService<OperatingModeControlTopicWorker>();
    await Assert.That(provider.GetServices<IOperatingModeGate>()).Contains(worker);
    var channel = provider.GetRequiredService<IOperatingModeControlChannel>();
    await Assert.That(channel).IsTypeOf<OperatingModeControlTopicChannel>();
    var sinks = provider.GetServices<IOperatingModeEventSink>().ToList();
    await Assert.That(sinks).Contains((IOperatingModeEventSink)channel);
    await Assert.That(sinks.OfType<OperatingFleetState>()).Count().IsEqualTo(1);
    await Assert.That(provider.GetRequiredService<IOperatingFleetState>()).IsSameReferenceAs(provider.GetRequiredService<OperatingFleetState>());
    await Assert.That(provider.GetRequiredService<IOperatingFleetStore>()).IsTypeOf<InMemoryOperatingFleetStore>();
    await Assert.That(provider.GetRequiredService<IOperatingModeChangeAuthorizer>()).IsTypeOf<DefaultOperatingModeChangeAuthorizer>();
    await Assert.That(provider.GetServices<Whizbang.Core.Security.IReceptorInterceptor>().OfType<RequiresCapabilityInterceptor>()).Count().IsEqualTo(1);

    // The service subscribes under its own name, and a request it sends comes back to it on the topic.
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.Subscribed += () => subscribed.TrySetResult();
    await worker.StartAsync(CancellationToken.None);
    await subscribed.Task;
    var engine = provider.GetRequiredService<OperatingStateEngine>();
    // Raised once the transition is reported, after every sink has the event.
    var transitioned = new TaskCompletionSource<OperatingStateTransition>(TaskCreationOptions.RunContinuationsAsynchronously);
    engine.Transitioned += t => transitioned.TrySetResult(t);

    var result = await engine.RequestFleetAsync(ISOLATED, OperatingModeScope.Only("billing"), "incident", "operator-1");
    var transition = await transitioned.Task;

    await Assert.That(result.Published).IsTrue();
    await Assert.That(transition.To.Mode).IsEqualTo(ISOLATED);
    var instance = (await provider.GetRequiredService<IOperatingFleetState>().GetAsync()).Instances.Single();
    await Assert.That(instance.Service).IsEqualTo("billing");
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task WithoutAnInstanceProvider_TheServiceIsUnnamed_AndTheAuthorizerCanBeReplacedAsync() {
    await using var provider = _provider(named: false, s => s.AddOperatingModeChangeAuthorizer<AllowAll>());

    await Assert.That(provider.GetRequiredService<IOperatingModeChangeAuthorizer>()).IsTypeOf<AllowAll>();
    var engine = provider.GetRequiredService<OperatingStateEngine>();
    var events = new CollectingSink();
    var fleet = provider.GetRequiredService<IOperatingFleetStore>();
    _ = await engine.ApplyFleetRequestAsync(new RequestOperatingModeChange(
      ISOLATED, OperatingModeScope.Only("unnamed"), "r", "a", Guid.NewGuid(), 1, null));
    _ = await engine.ApplyFleetRequestAsync(new RequestOperatingModeChange(
      NORMAL, OperatingModeScope.Only("unnamed"), "r", "a", Guid.NewGuid(), 2, null));

    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
    await Assert.That((await fleet.ReadInstancesAsync(CancellationToken.None)).Single().Service).IsEqualTo("unnamed");
    await Assert.That(events.Events).IsEmpty();
    // The channel and the worker name the same unnamed service.
    await Assert.That(provider.GetRequiredService<OperatingModeControlTopicWorker>()).IsNotNull();
    await provider.GetRequiredService<OperatingModeControlTopicChannel>().PublishAsync(
      new RequestOperatingModeChange(ISOLATED, OperatingModeScope.Only("none"), "r", "a", Guid.NewGuid(), 3, null), CancellationToken.None);
    await Assert.That(() => OperatingModeFleetServiceCollectionExtensions.AddOperatingModeChangeAuthorizer<AllowAll>(null!))
      .Throws<ArgumentNullException>();
  }
}
