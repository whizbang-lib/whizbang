// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// A saga's completion watchdog has a receiver however the saga was declared.
/// </summary>
/// <remarks>
/// <para>
/// <c>BaseSagaService</c> arms a watchdog tick for every saga it starts, unconditionally. The
/// receiver for that tick was only ever generated into classes marked <c>[Saga]</c>, so a saga
/// service written by hand — a plain subclass registered with the container — armed a tick nothing
/// would ever handle. The tick was delivered on time, found no receptor, and was discarded without a
/// trace, which is how a saga stranded on one lost item stayed stranded with its safety net silently
/// absent.
/// </para>
/// <para>
/// The framework now owns a receiver that routes each tick, by saga name, to the saga service that
/// armed it. It registers only on the receiving side of the pipeline: a tick is armed for a future
/// time, and a receptor on the sending side would run at arming time and re-arm straight away.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaWatchdogTickRouter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaWatchdogTickRouterRegistrar.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaServiceCollectionExtensions.cs</code-under-test>
[Category("Sagas")]
public class SagaWatchdogTickRoutingTests {

  private static SagaCompletionWatchdogTickEvent _tick(string sagaName) => new() {
    StreamId = Guid.NewGuid(),
    SagaName = sagaName,
    EntityId = Guid.NewGuid(),
  };

  [Test]
  public async Task Router_DeliversATickToTheSagaThatArmedItAsync() {
    var importer = new RecordingParticipant("Import");
    var mapper = new RecordingParticipant("Mapping");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    services.AddScoped<ISagaWatchdogParticipant>(_ => mapper);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaWatchdogTickRouter(sp.GetRequiredService<IServiceScopeFactory>());

    var tick = _tick("Mapping");
    await router.HandleAsync(tick, CancellationToken.None);

    await Assert.That(mapper.Received).IsEquivalentTo([tick]);
    await Assert.That(importer.Received).IsEmpty()
      .Because("routing is by saga name; every other saga must see nothing");
  }

  [Test]
  public async Task Router_WithNoMatchingSaga_DoesNothingAsync() {
    var importer = new RecordingParticipant("Import");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaWatchdogTickRouter(sp.GetRequiredService<IServiceScopeFactory>());

    await router.HandleAsync(_tick("DeclaredWithTheSagaAttribute"), CancellationToken.None);

    await Assert.That(importer.Received).IsEmpty()
      .Because("a [Saga]-declared saga has its own generated receiver; routing it here too would re-arm twice");
  }

  /// <summary>A run's abandon deadline reaches the hand-written saga service that armed it, and no other.</summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-deadline-is-an-event</docs>
  [Test]
  public async Task DeadlineRouter_DeliversADeadlineToTheSagaThatArmedItAsync() {
    var importer = new RecordingParticipant("Import");
    var mapper = new RecordingParticipant("Mapping");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    services.AddScoped<ISagaWatchdogParticipant>(_ => mapper);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaAbandonDeadlineRouter(sp.GetRequiredService<IServiceScopeFactory>());
    var deadline = new SagaAbandonDeadlineEvent { StreamId = Guid.NewGuid(), SagaName = "Mapping", EntityId = Guid.NewGuid() };

    await router.HandleAsync(deadline, CancellationToken.None);

    await Assert.That(mapper.Deadlines).IsEquivalentTo([deadline]);
    await Assert.That(importer.Deadlines).IsEmpty().Because("routing is by saga name; every other saga must see nothing");
  }

  /// <summary>A deadline for a saga no participant serves is left alone: a [Saga] has its own generated receiver.</summary>
  [Test]
  public async Task DeadlineRouter_WithNoMatchingSaga_DoesNothingAsync() {
    var importer = new RecordingParticipant("Import");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaAbandonDeadlineRouter(sp.GetRequiredService<IServiceScopeFactory>());

    await router.HandleAsync(new SagaAbandonDeadlineEvent { SagaName = "DeclaredWithTheSagaAttribute" }, CancellationToken.None);

    await Assert.That(importer.Deadlines).IsEmpty();
  }

  /// <summary>
  /// A closed run's reclaim trigger reaches only the participant serving the saga that scheduled it (#2695), which decides
  /// from the run's bookkeeping; a participant that is not a saga service reclaims nothing.
  /// </summary>
  [Test]
  public async Task ReclaimRouter_DeliversATriggerToTheSagaThatScheduledItAsync() {
    var importer = new RecordingParticipant("Import");
    var mapper = new RecordingParticipant("Mapping");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    services.AddScoped<ISagaWatchdogParticipant>(_ => mapper);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaReclaimRouter(sp.GetRequiredService<IServiceScopeFactory>());
    var due = new SagaReclaimDueEvent { StreamId = Guid.NewGuid(), SagaName = "Mapping", EntityId = Guid.NewGuid() };

    await router.HandleAsync(due, CancellationToken.None);

    await Assert.That(mapper.Reclaims).IsEquivalentTo([due]);
    await Assert.That(importer.Reclaims).IsEmpty().Because("routing is by saga name; every other saga must see nothing");
    ISagaWatchdogParticipant plain = new RecordingParticipantService();
    await Assert.That(await plain.ReclaimClosedRunAsync(due, CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.Unsupported)
      .Because("a participant that does not implement the reclaim reclaims nothing");
  }

  /// <summary>A trigger for a saga no participant serves is left alone: a [Saga] has its own generated receiver.</summary>
  [Test]
  public async Task ReclaimRouter_WithNoMatchingSaga_DoesNothingAsync() {
    var importer = new RecordingParticipant("Import");
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => importer);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaReclaimRouter(sp.GetRequiredService<IServiceScopeFactory>());

    await router.HandleAsync(new SagaReclaimDueEvent { SagaName = "DeclaredWithTheSagaAttribute" }, CancellationToken.None);

    await Assert.That(importer.Reclaims).IsEmpty();
  }

  [Test]
  public async Task Registrar_RegistersTheRouterOnTheReceivingSideOnlyAsync() {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var sp = services.BuildServiceProvider();
    var registrar = new SagaWatchdogTickRouterRegistrar(sp, sp.GetRequiredService<IServiceScopeFactory>());

    await registrar.StartAsync(CancellationToken.None);
    await registrar.StopAsync(CancellationToken.None);

    await Assert.That(registry.Stages).IsEquivalentTo([LifecycleStage.PreInboxInline, LifecycleStage.PreInboxInline, LifecycleStage.PreInboxInline, LifecycleStage.PreInboxInline])
      .Because("a sending-side receptor would fire at arming and re-arm at once, and the post-inbox stage is skipped for a tick its own service published");
    await Assert.That(registry.Receptors[0]).IsTypeOf<SagaWatchdogTickRouter>();
    await Assert.That(registry.Receptors[1]).IsTypeOf<SagaAbandonDeadlineRouter>()
      .Because("a run's abandon deadline is scheduled and received by its own service, exactly as its ticks are");
    await Assert.That(registry.Receptors[2]).IsTypeOf<SagaReclaimRouter>()
      .Because("a closed run's reclaim trigger is scheduled and received by its own service too");
    await Assert.That(registry.Receptors[3]).IsTypeOf<SagaCancelRouter>()
      .Because("a cancel another service sends is received at the stage that captures a refusal for the sender");
  }

  /// <summary>
  /// #3427: the reclaim router removes every item stream of a closed run, batch by batch, inside one delivery, so it is
  /// registered with an inline long-running declaration: four hours unless the host's saga options say otherwise. The
  /// other routers do bounded work and are registered without one.
  /// </summary>
  [Test]
  public async Task Registrar_DeclaresTheReclaimRouterLongRunning_AndNoOtherAsync() {
    var byDefault = await _declarationsAsync(options: null);
    var configured = await _declarationsAsync(new SagaOptions { ClosedRunReclaimMaxDuration = TimeSpan.FromMinutes(90) });

    await Assert.That(byDefault).IsEquivalentTo([(typeof(SagaReclaimRouter), LongRunningDeclaration.Inline(TimeSpan.FromHours(4)))]);
    await Assert.That(configured).IsEquivalentTo([(typeof(SagaReclaimRouter), LongRunningDeclaration.Inline(TimeSpan.FromMinutes(90)))])
      .Because("the maximum is read from the saga options the host serves, when the router is registered");
  }

  private static async Task<List<(Type Receptor, LongRunningDeclaration LongRunning)>> _declarationsAsync(SagaOptions? options) {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    if (options is not null) {
      services.AddSingleton(options);
    }
    await using var sp = services.BuildServiceProvider();

    await new SagaWatchdogTickRouterRegistrar(sp, sp.GetRequiredService<IServiceScopeFactory>()).StartAsync(CancellationToken.None);

    await Assert.That(registry.Stages).Count().IsEqualTo(4);
    return registry.Declared;
  }

  [Test]
  public async Task Registrar_WhenTheRegistryIsTheNullDefault_StartsWithoutThrowingAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    await using var sp = services.BuildServiceProvider();
    var registrar = new SagaWatchdogTickRouterRegistrar(sp, sp.GetRequiredService<IServiceScopeFactory>());

    await registrar.StartAsync(CancellationToken.None);
  }

  [Test]
  public async Task Registrar_WithNoRegistry_StartsWithoutThrowingAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();
    var registrar = new SagaWatchdogTickRouterRegistrar(sp, sp.GetRequiredService<IServiceScopeFactory>());

    await registrar.StartAsync(CancellationToken.None);
  }

  [Test]
  public async Task AddWhizbangSagas_RegistersTheRouterRegistrarAsync() {
    var services = new ServiceCollection();

    services.AddWhizbangSagas();

    await Assert.That(services.Any(d => d.ServiceType == typeof(IHostedService)
                                     && d.ImplementationType == typeof(SagaWatchdogTickRouterRegistrar)))
      .IsTrue();
  }

  /// <summary>
  /// The router is registered at startup, so compile-time subscription discovery cannot see it; the tick's topic is
  /// subscribed only because a hand-written saga's registration declares it. #3078: the infrastructure alone declares
  /// none, so a service that runs no saga does not subscribe to the shared saga topic.
  /// </summary>
  [Test]
  public async Task AddSagaService_DeclaresTheTickAsConsumed_OnceHoweverOftenItIsCalledAsync() {
    var services = new ServiceCollection();

    services.AddWhizbangSagas();
    services.AddSagaService<RecordingParticipantService>("Recording", TimeSpan.FromHours(1));
    services.AddSagaService<RecordingParticipantService>("Recording", TimeSpan.FromHours(1));
    await using var sp = services.BuildServiceProvider();

    var declared = sp.GetServices<Whizbang.Core.Routing.IRuntimeEventSubscription>().Select(s => s.EventType).ToList();
    await Assert.That(declared.Count).IsEqualTo(3)
      .Because("declaring the tick, the deadline and the reclaim trigger twice must not subscribe to their topic twice");
    await Assert.That(declared[0] == typeof(SagaCompletionWatchdogTickEvent)).IsTrue()
      .Because("without the declaration the router listens on a topic the host never subscribes to");
    await Assert.That(declared[1] == typeof(SagaAbandonDeadlineEvent)).IsTrue();
    await Assert.That(declared[2] == typeof(SagaReclaimDueEvent)).IsTrue();
    var commands = sp.GetServices<Whizbang.Core.Routing.IRuntimeCommandSubscription>().Select(s => s.CommandType).ToList();
    await Assert.That(commands.Count == 1 && commands[0] == typeof(CancelSagaCommand)).IsTrue()
      .Because("the router receives the cancel only if the inbox subscribes to it, once however often it is declared");
  }

  [Test]
  public async Task AddSagaService_RegistersTheServiceAndItsWatchdogParticipationAsOneInstanceAsync() {
    var services = new ServiceCollection();

    services.AddSagaService<RecordingParticipantService>("Recording", TimeSpan.FromHours(1));
    await using var sp = services.BuildServiceProvider();
    await using var scope = sp.CreateAsyncScope();

    var concrete = scope.ServiceProvider.GetRequiredService<RecordingParticipantService>();
    var participant = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>().Single();

    await Assert.That(participant).IsSameReferenceAs(concrete)
      .Because("the tick must reach the same scoped service the rest of the scope is using");
  }

  private sealed class RecordingParticipant(string sagaName) : ISagaWatchdogParticipant {
    public List<SagaCompletionWatchdogTickEvent> Received { get; } = [];
    public List<SagaAbandonDeadlineEvent> Deadlines { get; } = [];
    public List<SagaReclaimDueEvent> Reclaims { get; } = [];
    public string SagaName => sagaName;

    public Task<SagaReclaimOutcome> ReclaimClosedRunAsync(SagaReclaimDueEvent due, CancellationToken cancellationToken) {
      Reclaims.Add(due);
      return Task.FromResult(SagaReclaimOutcome.Reclaimed);
    }

    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) {
      Deadlines.Add(deadline);
      return Task.FromResult(true);
    }

    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(
        SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) {
      Received.Add(tick);
      return Task.FromResult(WatchdogTickOutcome.ReArmed);
    }
  }

  /// <summary>A participant with a parameterless constructor, as a container-built saga service would be.</summary>
  internal sealed class RecordingParticipantService : ISagaWatchdogParticipant, ISagaRunStreamOwner {
    // A participant with no runs of its own: there is no run stream to register.
    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) { }

    public string SagaName => "Recording";
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(
        SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      Task.FromResult(WatchdogTickOutcome.Recovered);
  }

  private sealed class RecordingRegistry : IReceptorRegistry {
    public List<LifecycleStage> Stages { get; } = [];
    public List<object> Receptors { get; } = [];
    public List<(Type Receptor, LongRunningDeclaration LongRunning)> Declared { get; } = [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage {
      Stages.Add(stage);
      Receptors.Add(receptor);
    }

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage {
      Register(receptor, stage);
      Declared.Add((receptor.GetType(), longRunning));
    }

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage)
        where TMessage : IMessage => throw new NotSupportedException("the watchdog router has no response");

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException("never unregistered");

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage)
        where TMessage : IMessage => throw new NotSupportedException("never unregistered");

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
  }
}
