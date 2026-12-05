// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2847: the runtime receptor registry lists the types runtime receptors are registered for and says when that
/// changes, so the consumer directory advertises a receptor registered after startup (F10).
/// </summary>
public class RuntimeRegistrationEnumerationTests {
  // Public: the receptor generator discovers every receptor class in this assembly.
  /// <summary>A message the runtime receptors below handle.</summary>
  public sealed record RuntimeOnlyMessage : IMessage;

  public sealed class RuntimeReceptor : IReceptor<RuntimeOnlyMessage> {
    public ValueTask HandleAsync(RuntimeOnlyMessage message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  public sealed class RuntimeResponder : IReceptor<RuntimeOnlyMessage, int> {
    public ValueTask<int> HandleAsync(RuntimeOnlyMessage message, CancellationToken cancellationToken = default) => ValueTask.FromResult(1);
  }

  private static ServiceProvider _provider() {
    var services = new ServiceCollection();
    services.AddSingleton<Whizbang.Core.Unit.Dispatcher.Tests.Generated.GeneratedReceptorRegistry>();
    services.AddReceptorRegistryContribution<Whizbang.Core.Unit.Dispatcher.Tests.Generated.GeneratedReceptorRegistry>();
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task GeneratedRegistry_ListsRuntimeRegisteredTypes_AndRaisesAChangePerRegistrationAsync() {
    await using var provider = _provider();
    var registry = provider.GetRequiredService<IReceptorRegistry>();
    var changes = 0;
    void onChanged() {
      changes++;
    }
    registry.RuntimeRegistrationsChanged += onChanged;

    await Assert.That(registry.GetRuntimeMessageTypes()).IsEmpty();

    var receptor = new RuntimeReceptor();
    registry.Register(receptor, LifecycleStage.PostInboxInline);
    registry.Register<RuntimeOnlyMessage, int>(new RuntimeResponder(), LifecycleStage.PreOutboxInline);
    var removed = registry.Unregister(receptor, LifecycleStage.PostInboxInline);
    var notThere = registry.Unregister(receptor, LifecycleStage.PostInboxInline);
    registry.RuntimeRegistrationsChanged -= onChanged;
    registry.Register(new RuntimeReceptor(), LifecycleStage.PostInboxInline);

    Type[] expected = [typeof(RuntimeOnlyMessage)];
    await Assert.That(registry.GetRuntimeMessageTypes()).IsEquivalentTo(expected);
    await Assert.That(removed).IsTrue();
    await Assert.That(notThere).IsFalse();
    // Two registrations and one removal; a removal of nothing changes nothing, and a detached handler hears nothing.
    await Assert.That(changes).IsEqualTo(3);
  }

  [Test]
  public async Task ARegistryWithoutRuntimeRegistrations_ListsNone_AndNeverChangesAsync() {
    IReceptorRegistry registry = NullReceptorRegistry.Instance;
    var changes = 0;
    void onChanged() {
      changes++;
    }

    registry.RuntimeRegistrationsChanged += onChanged;
    registry.RuntimeRegistrationsChanged -= onChanged;

    await Assert.That(registry.GetRuntimeMessageTypes()).IsEmpty();
    await Assert.That(changes).IsEqualTo(0);
  }

  [Test]
  public async Task CompositeRegistry_ListsAndRaisesFromWhereRuntimeRegistrationsLiveAsync() {
    var home = new Whizbang.Core.Unit.Dispatcher.Tests.Generated.GeneratedReceptorRegistry();
    var composite = new CompositeReceptorRegistry([home, NullReceptorRegistry.Instance]);
    var changes = 0;
    void onChanged() {
      changes++;
    }

    composite.RuntimeRegistrationsChanged += onChanged;
    composite.Register(new RuntimeReceptor(), LifecycleStage.PostInboxInline);
    composite.RuntimeRegistrationsChanged -= onChanged;
    home.Register(new RuntimeReceptor(), LifecycleStage.PostInboxInline);

    Type[] expected = [typeof(RuntimeOnlyMessage)];
    await Assert.That(composite.GetRuntimeMessageTypes()).IsEquivalentTo(expected);
    await Assert.That(changes).IsEqualTo(1);
  }
}
