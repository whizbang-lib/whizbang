// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;
using Whizbang.Sagas.Tests.Generators;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A run can be canceled from another service (#2694): the owning service receives <see cref="CancelSagaCommand"/>
/// through the real receptor registry and invoker, at the stage the inbox dispatches it, and either cancels the run and
/// answers <see cref="SagaCancelAccepted"/>, or refuses the command so the sender receives <see cref="CommandRefused"/>
/// with the code to branch on, with no retry and no dead letter. A <c>[Saga]</c> answers through its generated
/// receptor; a saga service registered with <c>AddSagaService</c> through the framework's router.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaCancelRouter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/CancelSagaCommand.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaUnknownException.cs</code-under-test>
[Category("Integration")]
[Category("Saga")]
public class SagaCancelCommandTests {

  /// <summary>
  /// A generated saga's run is canceled by the command and the sender is answered: the run's cancel and rollback are
  /// published, the answer says this cancel decided the run, and nothing is refused.
  /// </summary>
  [Test]
  public async Task CancelCommand_AcceptedRun_RespondsAcceptedAsync() {
    var emitter = _emitter();
    var command = new CancelSagaCommand(GeneratorTestDefaultSaga.SagaName, Guid.CreateVersion7(), Guid.CreateVersion7(), "the operator stopped it");

    var refusals = await _deliverAsync(emitter, command, handWritten: false);

    await Assert.That(refusals).IsEmpty();
    var accepted = emitter.Published.OfType<SagaCancelAccepted>().Single();
    await Assert.That((accepted.SagaName, accepted.SagaId, accepted.Status, accepted.IsClosed))
      .IsEqualTo((GeneratorTestDefaultSaga.SagaName, command.SagaId, SagaCancelStatus.Canceled, false));
    await Assert.That(accepted.StreamId).IsEqualTo(SagaCancelAccepted.StreamOf(command.SagaId))
      .Because("the answer is ephemeral and never written on the run's own stream");
    await Assert.That(emitter.Published.OfType<SagaCanceledEvent>().Single().Reason).IsEqualTo("the operator stopped it");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>
  /// A run another ending won first refuses the command with <c>saga-run-closed</c>: the sender is told, and nothing is
  /// published for the run.
  /// </summary>
  [Test]
  public async Task CancelCommand_FinalRun_IsRefusedWithSagaRunClosedAsync() {
    var emitter = _emitter();
    var command = new CancelSagaCommand(GeneratorTestDefaultSaga.SagaName, Guid.CreateVersion7(), Guid.CreateVersion7(), "too late");
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(command.SagaName, command.SagaId),
      SagaFinalityGuard.HolderId(command.SagaName, command.SagaId, SagaStatus.Completed), CancellationToken.None);

    var refusals = await _deliverAsync(emitter, command, handWritten: false);

    var refused = await Assert.That(refusals.Single()).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.Code).IsEqualTo(SagaRunClosedException.CODE);
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// A command naming a saga this service does not host is refused with <c>saga-unknown</c>, and every saga this service
  /// does host leaves it alone.
  /// </summary>
  [Test]
  public async Task CancelCommand_UnknownSaga_IsRefusedWithSagaUnknownAsync() {
    var emitter = _emitter();
    var command = new CancelSagaCommand("NoSuchSagaHere", Guid.CreateVersion7(), Guid.CreateVersion7(), "stop");

    var refusals = await _deliverAsync(emitter, command, handWritten: true);

    var refused = await Assert.That(refusals.Single()).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.Code).IsEqualTo(SagaUnknownException.CODE);
    await Assert.That(refused.Reason).Contains("NoSuchSagaHere");
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// A hand-written saga service registered with <c>AddSagaService</c> receives the command through the framework's
  /// router, which hands it to the participant of the named saga.
  /// </summary>
  [Test]
  public async Task CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync() {
    var emitter = _emitter();
    var command = new CancelSagaCommand(ProbeSaga.SagaName, Guid.CreateVersion7(), Guid.CreateVersion7(), "stop");

    var refusals = await _deliverAsync(emitter, command, handWritten: true);

    await Assert.That(refusals).IsEmpty();
    await Assert.That(emitter.Published.OfType<SagaCanceledEvent>().Single().SagaName).IsEqualTo(ProbeSaga.SagaName);
    await Assert.That(emitter.Published.OfType<SagaCancelAccepted>().Single().Status).IsEqualTo(SagaCancelStatus.Canceled);
  }

  /// <summary>
  /// A command for a generated saga reaches its generated receptor only: the router recognizes the saga by its declared
  /// timeframe and leaves the command to it, so the run is canceled once and nothing is refused.
  /// </summary>
  [Test]
  public async Task CancelCommand_GeneratedSaga_IsLeftToItsOwnReceptorAsync() {
    var emitter = _emitter();
    var command = new CancelSagaCommand(GeneratorTestChainedSaga.SagaName, Guid.CreateVersion7(), Guid.CreateVersion7(), "stop");

    var refusals = await _deliverAsync(emitter, command, handWritten: true);

    await Assert.That(refusals).IsEmpty();
    await Assert.That(emitter.Published.OfType<SagaCanceledEvent>().Single().SagaName).IsEqualTo(GeneratorTestChainedSaga.SagaName);
  }

  private static ClaimTableEmitter _emitter() =>
    new(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero))));

  /// <summary>
  /// Delivers the command as the inbox does, at the pre-inbox stage through the host's real registry and invoker, after
  /// the host started its routers; returns what the invoker cascaded to the sender.
  /// </summary>
  private static async Task<IReadOnlyList<object>> _deliverAsync(ClaimTableEmitter emitter, CancelSagaCommand command, bool handWritten) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<ISagaEventEmitter>(emitter);
    services.AddGeneratorTestDefaultSaga();
    services.AddGeneratorTestChainedSaga();
    services.AddGeneratorTestCustomBaseSaga();
    if (handWritten) {
      services.AddSagaService<ProbeSagaService>(ProbeSaga.SagaName, TimeSpan.FromHours(1));
      services.AddSingleton<IReadOnlyList<Whizbang.Sagas.Models.IncompleteSaga>>([]);
    }
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddReceptors(services);
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddWhizbangReceptorRegistry(services);
    await using var provider = services.BuildServiceProvider();
    await new SagaWatchdogTickRouterRegistrar(provider, provider.GetRequiredService<IServiceScopeFactory>()).StartAsync(CancellationToken.None);
    await using var scope = provider.CreateAsyncScope();
    var cascader = new RecordingCascader();
    var invoker = new ReceptorInvoker(provider.GetRequiredService<IReceptorRegistry>(), scope.ServiceProvider, cascader);

    await invoker.InvokeAsync(new MessageEnvelope<CancelSagaCommand> {
      MessageId = MessageId.New(),
      Payload = command,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    }, LifecycleStage.PreInboxInline);
    return cascader.Cascaded;
  }

  private sealed class RecordingCascader : IEventCascader {
    private readonly List<object> _cascaded = [];
    public IReadOnlyList<object> Cascaded { get { lock (_cascaded) { return [.. _cascaded]; } } }
    public Task CascadeFromResultAsync(object result, IMessageEnvelope? sourceEnvelope, DispatchModes? receptorDefault = null, CancellationToken cancellationToken = default) {
      lock (_cascaded) {
        _cascaded.Add(result);
      }
      return Task.CompletedTask;
    }
  }
}
