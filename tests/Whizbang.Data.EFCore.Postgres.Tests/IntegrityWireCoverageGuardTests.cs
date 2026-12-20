// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3215: every message the stream-integrity loop puts on the wire is bounded by the transport's message size limit. The
/// loop's messages are found by machine: the driver's receptor registrars are run, and every message an integrity receptor
/// is registered for (the loop's requests and answers, as the addressee receives them) must have a rule on the integrity
/// wire (<see cref="IntegrityWireRules.Kinds"/>) or be named, with why, as needing none
/// (<see cref="IntegrityWireRules.NotOnTheIntegrityWire"/>). A new integrity message fails this test until it is given one.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
[Category("Shard1")]
public class IntegrityWireCoverageGuardTests {
  [Test]
  public async Task EveryMessageAnIntegrityReceptorReceives_HasARuleOnTheIntegrityWire_OrIsNamedAsNeedingNoneAsync() {
    var received = await _integrityMessagesAsync();

    await Assert.That(received).Contains(typeof(RequestIntegrityManifest))
      .Because("the registrars ran and registered the loop's receptors: an empty set would prove nothing");
    List<string> uncovered = [.. received
      .Where(t => !IntegrityWireRules.Kinds.ContainsKey(t) && !IntegrityWireRules.NotOnTheIntegrityWire.ContainsKey(t))
      .Select(t => t.FullName!)];
    await Assert.That(uncovered).IsEmpty()
      .Because("an integrity message with no rule on the wire can be refused by the transport, retried and dropped (#3215)");
  }

  [Test]
  public async Task EveryRuleOnTheIntegrityWire_IsForAMessageAnIntegrityReceptorReceivesAsync() {
    var received = await _integrityMessagesAsync();

    List<string> stale = [.. IntegrityWireRules.Kinds.Keys.Concat(IntegrityWireRules.NotOnTheIntegrityWire.Keys)
      .Where(t => !received.Contains(t))
      .Select(t => t.FullName!)];
    await Assert.That(stale).IsEmpty()
      .Because("a rule for a message nothing receives is a rule nothing exercises");
  }

  // Runs every receptor registrar of the driver against a registry that records what integrity receptors it registers.
  private static async Task<HashSet<Type>> _integrityMessagesAsync() {
    var registry = new RecordingRegistry();
    var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton<IReceptorRegistry>(registry)
      .AddSingleton<IntegrityDeliveryRegistry>()
      .BuildServiceProvider();
    var registrars = typeof(IntegrityManifestRequestReceptor).Assembly.GetTypes()
      .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IHostedService).IsAssignableFrom(t)
        && t.Name.EndsWith("ReceptorRegistrar", StringComparison.Ordinal))
      .ToList();
    foreach (var registrar in registrars) {
      var hosted = (IHostedService)ActivatorUtilities.CreateInstance(services, registrar);
      await hosted.StartAsync(CancellationToken.None);
    }
    return registry.IntegrityMessages;
  }

  private sealed class RecordingRegistry : IReceptorRegistry {
    public HashSet<Type> IntegrityMessages { get; } = [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage {
      if (receptor is IntegrityDeferringReceptor<TMessage>) {
        IntegrityMessages.Add(typeof(TMessage));
      }
    }
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }
}
