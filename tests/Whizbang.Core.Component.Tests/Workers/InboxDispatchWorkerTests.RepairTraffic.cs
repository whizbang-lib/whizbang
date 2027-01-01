// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Report-only is bilateral on the consumer side: a <see cref="RedeliveryComposite"/> reaching a consumer
/// whose <see cref="StreamIntegrityOptions.RepairMode"/> is <see cref="IntegrityRepairMode.ReportOnly"/>
/// completes without fan-out (the bundle row is deleted, no children, no pre-fanout receptors), an opted-in
/// consumer fans it out, and ordinary composites are untouched by the mode.
/// </summary>
public partial class InboxDispatchWorkerTests {
  private static RedeliveryComposite _redeliveryBundle(int innerCount) {
    var composite = new RedeliveryComposite { OriginServiceId = (Guid)TrackedGuid.New() };
    for (var i = 0; i < innerCount; i++) {
      composite.InnerPayloads.Add(JsonElement.Parse("{}"));
      composite.InnerTypeNames.Add(typeof(InnerImportEvent).AssemblyQualifiedName!);
      composite.InnerEventIds.Add((Guid)TrackedGuid.New());
    }
    return composite;
  }

  private static async Task<(HandlerCommitRequest Routed, List<CapturedLog> Log)> _runCompositeUnderRepairModeAsync(
      ICompositeEvent composite, IntegrityRepairMode repairMode) {
    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();
    var sp = new ServiceCollection()
      .AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer())
      .AddSingleton<IReceptorInvoker>(new DirectiveInvoker(FanoutDirective.Proceed))
      .BuildServiceProvider();
    var logger = new CapturingLogger<InboxDispatchWorker>();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions { PartitionCount = 1 }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: logger,
      integrityOptions: Options.Create(new StreamIntegrityOptions { RepairMode = repairMode }),
      lifecycleMessageDeserializer: new FakeCompositeDeserializer(composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PostInboxInlineRegistry(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await inbox.WriteAsync(_makeWork(), cts.Token);
    var routed = await handlerCommit.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
    return (routed, logger.Snapshot());
  }

  [Test]
  public async Task RedeliveryBundle_UnderReportOnly_CompletesWithoutFanOutAsync() {
    var (routed, log) = await _runCompositeUnderRepairModeAsync(_redeliveryBundle(2), IntegrityRepairMode.ReportOnly);

    await Assert.That(routed.NewInboxMessages is null || routed.NewInboxMessages.Count == 0).IsTrue()
      .Because("a consumer that opted down from repair folds in no repair: the bundle produces no children");
    await Assert.That(routed.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored)
      .Because("the bundle row is deleted like a skipped composite: never event-stored, never retried");
    await Assert.That(log.Any(e => e.Message.Contains("RepairMode is ReportOnly", StringComparison.Ordinal))).IsTrue()
      .Because("an operator must be able to see that repair data was dropped and why");
  }

  [Test]
  public async Task RedeliveryBundle_UnderAutoRepairCapped_FansOutAsync() {
    var (routed, log) = await _runCompositeUnderRepairModeAsync(_redeliveryBundle(2), IntegrityRepairMode.AutoRepairCapped);

    await Assert.That(routed.NewInboxMessages?.Count ?? 0).IsEqualTo(2)
      .Because("the opted-in consumer folds the bundle in: one child row per inner event");
    await Assert.That(log.Any(e => e.Message.Contains("RepairMode is ReportOnly", StringComparison.Ordinal))).IsFalse();
  }

  /// <summary>
  /// Report-only opts out of AUTOMATIC repair. A bundle an operator asked for (#1028) is applied, so the operator's
  /// repair for events lost in transport works on a service that never enabled automatic repair.
  /// </summary>
  [Test]
  public async Task OperatorRequestedBundle_UnderReportOnly_FansOutAsync() {
    var bundle = _redeliveryBundle(2);
    var operatorBundle = new RedeliveryComposite {
      OriginServiceId = bundle.OriginServiceId,
      InnerPayloads = bundle.InnerPayloads,
      InnerTypeNames = bundle.InnerTypeNames,
      InnerEventIds = bundle.InnerEventIds,
      OperatorRequested = true,
    };

    var (routed, log) = await _runCompositeUnderRepairModeAsync(operatorBundle, IntegrityRepairMode.ReportOnly);

    await Assert.That(routed.NewInboxMessages?.Count ?? 0).IsEqualTo(2);
    await Assert.That(log.Any(e => e.Message.Contains("RepairMode is ReportOnly", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task OrdinaryComposite_UnderReportOnly_StillFansOutAsync() {
    var composite = new BulkComposite(new InnerImportEvent("J-1"), new InnerImportEvent("J-2"));

    var (routed, _) = await _runCompositeUnderRepairModeAsync(composite, IntegrityRepairMode.ReportOnly);

    await Assert.That(routed.NewInboxMessages?.Count ?? 0).IsEqualTo(2)
      .Because("the mode governs repair traffic only; a domain composite is not repair");
  }
}
