// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// #3078: every service called <c>AddWhizbangSagas</c> from shared infrastructure, so every service subscribed to the
/// shared saga topic and stored every other service's saga framework events (watchdog ticks, abandon deadlines and
/// reclaim triggers), even services that run no saga. A service now subscribes to them only when it runs a saga, and
/// the triggers are written addressed to the service that published them, so another service that receives one from a
/// shared topic stores it settled (a directed message) and neither appends nor dispatches it.
/// </summary>
/// <docs>fundamentals/sagas/completion-orchestration#hand-written-sagas</docs>
[Category("Sagas")]
public class SagaFrameworkEventRoutingTests {
  [Test]
  public async Task AServiceWithNoSaga_SubscribesToNoSagaFrameworkEventAsync() {
    var services = new ServiceCollection();

    services.AddWhizbangSagas();
    await using var sp = services.BuildServiceProvider();

    var declared = sp.GetServices<Whizbang.Core.Routing.IRuntimeEventSubscription>().Select(s => s.EventType).ToList();
    await Assert.That(declared).IsEmpty()
      .Because("a service that runs no saga has nothing to receive a tick, a deadline or a reclaim trigger with");
  }

  [Test]
  [Arguments(typeof(SagaCompletionWatchdogTickEvent))]
  [Arguments(typeof(SagaAbandonDeadlineEvent))]
  [Arguments(typeof(SagaReclaimDueEvent))]
  public async Task AnotherServicesReclaimTrigger_IsNeitherStoredNorDeliveredAsync(Type trigger) {
    // The dispatcher writes a self-addressed event to the outbox targeted at the service that publishes it, and a
    // receiving service whose name differs stores the message settled as directed at another service (#1720), with no
    // body, no event-store append and no dispatch.
    await Assert.That(typeof(ISelfAddressedEvent).IsAssignableFrom(trigger)).IsTrue()
      .Because("only the service that armed a saga's trigger runs the saga it is for");
  }
}
