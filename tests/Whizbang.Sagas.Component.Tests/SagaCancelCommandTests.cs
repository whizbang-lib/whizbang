// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
/// with the code to branch on, with no retry and no dead letter. A host that does not own the saga drops the command. A <c>[Saga]</c> answers through its generated
/// receptor; a saga service registered with <c>AddSagaService</c> through the framework's router.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaCancelRouter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/CancelSagaCommand.cs</code-under-test>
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
  /// <docs>fundamentals/sagas/closing-the-books#design-cross-service-cancel-is-a-command</docs>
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
  /// A host that does not own the named saga drops the command (#2694): it completes without throwing, nothing is
  /// refused or published, and a Debug line names the saga. Every saga host receives the command until owner-only
  /// routing (#2740), so a non-owner must never answer it.
  /// </summary>
  [Test]
  public async Task CancelCommand_NonOwner_CompletesWithoutRefusingAndLogsAtDebugAsync() {
    var emitter = _emitter();
    var logged = new List<(LogLevel Level, string Message)>();
    var command = new CancelSagaCommand("OwnedByAnotherService", Guid.CreateVersion7(), Guid.CreateVersion7(), "stop");

    var refusals = await _deliverAsync(emitter, command, handWritten: true, logged);

    await Assert.That(refusals).IsEmpty().Because("a non-owner never refuses: the owner's answer is the only one");
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(logged.Any(l => l.Level == LogLevel.Debug && l.Message.Contains("OwnedByAnotherService", StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>
  /// Two hosts with different sagas receive one cancel, as the shared command subscription delivers it to both: the
  /// owner cancels the run and answers, the other drops it, so the sender gets exactly one answer and no refusal.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-non-owner-drops-the-cancel</docs>
  [Test]
  public async Task CancelCommand_TwoHostsWithDifferentSagas_ExactlyOneAnswersAndNoneRefusesAsync() {
    var owner = _emitter();
    var other = _emitter();
    var command = new CancelSagaCommand(HandWrittenCancelSaga.NAME, Guid.CreateVersion7(), Guid.CreateVersion7(), "stop");

    var ownerRefusals = await _deliverAsync(owner, command, handWritten: false, logged: null, ownsHandWritten: true);
    var otherRefusals = await _deliverAsync(other, command, handWritten: true);

    await Assert.That(ownerRefusals.Concat(otherRefusals).OfType<CommandRefused>()).IsEmpty();
    var answers = owner.Published.Concat(other.Published).OfType<SagaCancelAccepted>().ToList();
    await Assert.That(answers.Count).IsEqualTo(1);
    await Assert.That(answers[0].SagaName).IsEqualTo(HandWrittenCancelSaga.NAME);
    await Assert.That(other.Published).IsEmpty().Because("the host that does not own the saga does nothing for the run");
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
  private static async Task<IReadOnlyList<object>> _deliverAsync(
      ClaimTableEmitter emitter, CancelSagaCommand command, bool handWritten,
      List<(LogLevel Level, string Message)>? logged = null, bool ownsHandWritten = false) {
    var services = new ServiceCollection();
    services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace));
    if (logged is not null) {
      services.AddSingleton<ILoggerProvider>(new ListLoggerProvider(logged));
    }
    if (ownsHandWritten) {
      services.AddSagaService<HandWrittenCancelSaga>(HandWrittenCancelSaga.NAME, TimeSpan.FromHours(1));
    }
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

  /// <summary>A hand-written saga service only the owning host registers.</summary>
  internal sealed class HandWrittenCancelSaga(ISagaEventEmitter emitter, SagaOptions options)
    : BaseSagaService<ProbeSaga.InitiatedEvent, ProbeSaga.ItemsDispatchedEvent, ProbeSaga.ItemStartedEvent,
                      ProbeSaga.ItemCompletedEvent, ProbeSaga.ItemFailedEvent, ProbeSaga.CompletedEvent,
                      ProbeSaga.ResetEvent, ProbeSaga.HookStartedEvent, ProbeSaga.HookCompletedEvent>(
        NAME, emitter, itemRepository: null, terminalReader: null, options, NullLogger.Instance) {
    public const string NAME = "HandWrittenCancelOwner";

    protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.CompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) => new();
  }

  private sealed class ListLoggerProvider(List<(LogLevel Level, string Message)> logged) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(logged);
    public void Dispose() { }

    private sealed class ListLogger(List<(LogLevel Level, string Message)> logged) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (logged) {
          logged.Add((logLevel, formatter(state, exception)));
        }
      }
    }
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
