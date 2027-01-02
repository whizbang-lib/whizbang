// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Unit.Messaging.Tests.Generated;
using static Whizbang.Core.Tests.Messaging.ReceptorRegistryRuntimeRegistrationTests;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A receptor registered at runtime states its long-running declaration at registration (#3427), the fact
/// <see cref="LongRunningAttribute"/> states on a compiled receptor: the generated registry and the registry over
/// several assemblies carry it on the entry; a registration without one carries none.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/Templates/ReceptorRegistryTemplate.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeReceptorRegistry.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IReceptorRegistry.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
public class ReceptorRegistryLongRunningRegistrationTests {
  private static readonly LongRunningDeclaration _twoHours = LongRunningDeclaration.Inline(TimeSpan.FromHours(2));

  private static IReceptorRegistry _generatedRegistry() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider().GetRequiredService<IReceptorRegistry>();
  }

  private static ReceptorInfo _runtimeEntry(IReceptorRegistry registry, Type messageType) =>
    registry.GetReceptorsFor(messageType, LifecycleStage.PostOutboxInline)
      .Single(r => r.ReceptorId.StartsWith("runtime_", StringComparison.Ordinal));

  [Test]
  public async Task AVoidReceptorRegisteredWithADeclaration_CarriesItAsync() {
    var registry = _generatedRegistry();

    registry.Register<RuntimeRegistrationTestEvent>(new RuntimeRegistrationTestReceptor(), LifecycleStage.PostOutboxInline, _twoHours);

    await Assert.That(_runtimeEntry(registry, typeof(RuntimeRegistrationTestEvent)).LongRunning).IsEqualTo(_twoHours);
  }

  [Test]
  public async Task AResponseReceptorRegisteredWithADeclaration_CarriesItAsync() {
    var registry = _generatedRegistry();

    registry.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(
      new RuntimeRegistrationResponseReceptor(), LifecycleStage.PostOutboxInline, _twoHours);

    await Assert.That(_runtimeEntry(registry, typeof(RuntimeRegistrationTestCommand)).LongRunning).IsEqualTo(_twoHours);
  }

  [Test]
  public async Task AReceptorRegisteredWithoutADeclaration_CarriesNoneAsync() {
    var registry = _generatedRegistry();

    registry.Register<RuntimeRegistrationTestEvent>(new RuntimeRegistrationTestReceptor(), LifecycleStage.PostOutboxInline);
    registry.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(
      new RuntimeRegistrationResponseReceptor(), LifecycleStage.PostOutboxInline);

    await Assert.That(_runtimeEntry(registry, typeof(RuntimeRegistrationTestEvent)).LongRunning).IsNull();
    await Assert.That(_runtimeEntry(registry, typeof(RuntimeRegistrationTestCommand)).LongRunning).IsNull();
  }

  [Test]
  public async Task ANullDeclaration_OrANullReceptor_IsRefusedAsync() {
    var registry = _generatedRegistry();

    await Assert.That(() => registry.Register<RuntimeRegistrationTestEvent>(new RuntimeRegistrationTestReceptor(), LifecycleStage.PostOutboxInline, null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => registry.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(
      new RuntimeRegistrationResponseReceptor(), LifecycleStage.PostOutboxInline, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => registry.Register<RuntimeRegistrationTestEvent>(null!, LifecycleStage.PostOutboxInline, _twoHours))
      .Throws<ArgumentNullException>();
    await Assert.That(() => registry.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(null!, LifecycleStage.PostOutboxInline, _twoHours))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheRegistryOverSeveralAssemblies_HandsTheDeclarationToItsRuntimeHomeAsync() {
    var home = new Recording();
    var registry = new CompositeReceptorRegistry([home, new Recording()]);

    registry.Register<RuntimeRegistrationTestEvent>(new RuntimeRegistrationTestReceptor(), LifecycleStage.PostInboxInline, _twoHours);
    registry.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(
      new RuntimeRegistrationResponseReceptor(), LifecycleStage.PostInboxInline, _twoHours);

    await Assert.That(home.Declared).IsEquivalentTo([
      (typeof(RuntimeRegistrationTestEvent), LifecycleStage.PostInboxInline, _twoHours),
      (typeof(RuntimeRegistrationTestCommand), LifecycleStage.PostInboxInline, _twoHours),
    ]);
  }

  [Test]
  public async Task ARegistryWrittenBeforeTheDeclaration_RegistersTheReceptorWithoutItAsync() {
    // The interface's default: the receptor is registered, and runs under the default renewal cap.
    var registry = new Minimal();
    IReceptorRegistry asInterface = registry;

    asInterface.Register<RuntimeRegistrationTestEvent>(new RuntimeRegistrationTestReceptor(), LifecycleStage.PostInboxInline, _twoHours);
    asInterface.Register<RuntimeRegistrationTestCommand, RuntimeRegistrationTestResult>(
      new RuntimeRegistrationResponseReceptor(), LifecycleStage.PostInboxInline, _twoHours);

    await Assert.That(registry.Registered).IsEquivalentTo([
      (typeof(RuntimeRegistrationTestEvent), LifecycleStage.PostInboxInline),
      (typeof(RuntimeRegistrationTestCommand), LifecycleStage.PostInboxInline),
    ]);
  }

  private class Minimal : IReceptorRegistry {
    public List<(Type MessageType, LifecycleStage Stage)> Registered { get; } = [];
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => Registered.Add((typeof(TMessage), stage));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => Registered.Add((typeof(TMessage), stage));
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private sealed class Recording : Minimal, IReceptorRegistry {
    public List<(Type MessageType, LifecycleStage Stage, LongRunningDeclaration LongRunning)> Declared { get; } = [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage =>
      Declared.Add((typeof(TMessage), stage, longRunning));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage =>
      Declared.Add((typeof(TMessage), stage, longRunning));
  }
}
