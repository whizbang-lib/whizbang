// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;
using Whizbang.Sagas.Tests;
using Whizbang.Sagas.Tests.Generators;

namespace Whizbang.Sagas.Component.Tests.Services;

/// <summary>
/// Closing does not seal the saga stream (decision 9 of the closing-the-books design): a watchdog tick
/// scheduled before the run closed still arrives, and it is absorbed, not refused. Delivered at the inbox
/// stage through the real registry, invoker and router, it ends its chain on the closed marker, publishes
/// nothing and throws nothing, so there is nothing to retry and nothing to dead-letter (#2690).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
[Category("Saga")]
public class SagaClosedRunLateTickTests {

  /// <summary>
  /// A watchdog tick that reaches a closed run after its progress was reclaimed ends the run's chain on the closed marker:
  /// it publishes nothing and is not turned into a dead letter, because closing does not seal the saga stream.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-closing-does-not-seal</docs>
  [Test]
  public async Task ClosedRun_LateWatchdogTick_IsAbsorbedWithoutADeadLetterAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero))));
    var sagaId = Guid.CreateVersion7();
    var entityId = Guid.CreateVersion7();
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(ProbeSaga.SagaName, sagaId), Guid.CreateVersion7(), CancellationToken.None);
    // Progress reclaimed: the projection's counts no longer reach the total.
    var projection = new BaseSagaModel { Id = sagaId, SagaName = ProbeSaga.SagaName, EntityId = entityId, TotalItems = 3 };
    var participant = new RecordingParticipant(new ProbeSagaService(emitter, [new IncompleteSaga(projection, null)]));
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<ISagaEventEmitter>(emitter);
    // The [Saga]-declared sagas compiled into this assembly, whose generated tick receivers resolve them.
    services.AddGeneratorTestDefaultSaga();
    services.AddGeneratorTestCustomBaseSaga();
    services.AddGeneratorTestChainedSaga();
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddReceptors(services);
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddWhizbangReceptorRegistry(services);
    services.AddWhizbangSagas();
    services.AddScoped<ISagaWatchdogParticipant>(_ => participant);
    await using var provider = services.BuildServiceProvider();
    await provider.GetServices<IHostedService>().OfType<SagaWatchdogTickRouterRegistrar>().Single().StartAsync(CancellationToken.None);

    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(provider.GetRequiredService<IReceptorRegistry>(), scope.ServiceProvider);
    await invoker.InvokeAsync(new MessageEnvelope<SagaCompletionWatchdogTickEvent> {
      MessageId = MessageId.New(),
      Payload = new SagaCompletionWatchdogTickEvent { StreamId = sagaId, SagaName = ProbeSaga.SagaName, EntityId = entityId, RescheduleCount = 3 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    }, LifecycleStage.PreInboxInline);

    await Assert.That(participant.Outcomes).IsEquivalentTo([WatchdogTickOutcome.AlreadyComplete])
      .Because("the late tick reached the saga once and ended its chain on the closed marker");
    await Assert.That(emitter.Published).IsEmpty()
      .Because("no next tick, no stall and no completion for a run whose books are closed");
  }

  /// <summary>Forwards ticks to the saga service and records each outcome.</summary>
  private sealed class RecordingParticipant(ISagaWatchdogParticipant inner) : ISagaWatchdogParticipant {
    private readonly Lock _lock = new();
    private readonly List<WatchdogTickOutcome> _outcomes = [];

    public string SagaName => inner.SagaName;

    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken)
      => inner.CancelAsync(command, cancellationToken);

    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken)
      => inner.AbandonAtDeadlineAsync(deadline, cancellationToken);

    public IReadOnlyList<WatchdogTickOutcome> Outcomes {
      get {
        lock (_lock) {
          return [.. _outcomes];
        }
      }
    }

    public async Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) {
      var outcome = await inner.TryRecoverViaWatchdogTickAsync(tick, cancellationToken);
      lock (_lock) {
        _outcomes.Add(outcome);
      }
      return outcome;
    }
  }
}
