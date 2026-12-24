// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.ReturnedOwnFixtures.Consumer;
using Whizbang.ReturnedOwnFixtures.Origin;

namespace Whizbang.ReturnedOwnFixtures.Origin {
  /// <summary>An event of the namespace the receiving service owns: only it writes one.</summary>
  internal sealed record StepApproved(string Id) : Whizbang.Core.IEvent;

  /// <summary>A command of the namespace the receiving service owns: another service may send one.</summary>
  internal sealed record ApproveStep(string Id) : Whizbang.Core.ICommand;
}

namespace Whizbang.ReturnedOwnFixtures.Consumer {
  /// <summary>An event of the sending service's own namespace.</summary>
  internal sealed record NoteAdded(string Id) : Whizbang.Core.IEvent;
}

namespace Whizbang.Core.Tests.Workers {
  /// <summary>
  /// #3246 at the dispatch seam: a composite's children that are this service's own events, attributed to another service,
  /// are refused before they are stored. An origin had stored its own events as received from a consumer that answered a
  /// repair with them: composite children under ids only the consumer derived, and plain events under the origin's own ids
  /// after it removed its copies. Both arrive the same way, as children of a composite the consumer names as their origin,
  /// so both are refused by the same rule (<see cref="ReturnedOwnEvents"/>): the type's namespace is owned here.
  /// </summary>
  public partial class InboxDispatchWorkerCompositeCommitTests {
    private const int RETURNED_OWN_EVENTS_REFUSED_EVENT_ID = 91;
    private const string OWNED_DOMAIN = "Whizbang.ReturnedOwnFixtures.Origin";
    private const string STEP_APPROVED = "Whizbang.ReturnedOwnFixtures.Origin.StepApproved, Origin.Contracts";
    private const string SESSION_ENDED = "Whizbang.ReturnedOwnFixtures.Origin.Sessions.SessionEnded, Origin.Contracts";
    private const string NOTE_ADDED = "Whizbang.ReturnedOwnFixtures.Consumer.NoteAdded, Consumer.Contracts";

    private static readonly Guid _localService = Guid.Parse("0a000000-0000-7000-8000-00000000000a");
    private static readonly Guid _consumerService = Guid.Parse("0b000000-0000-7000-8000-00000000000b");

    private static RoutingOptions _ownsOriginContracts() {
      var routing = new RoutingOptions();
      routing.OwnDomains(OWNED_DOMAIN);
      return routing;
    }

    private static RedeliveryComposite _answer(Guid origin, params (Guid Id, string Type)[] children) {
      var stream = (Guid)TrackedGuid.New();
      return new RedeliveryComposite {
        StreamId = stream,
        OriginServiceId = origin,
        InnerEventIds = [.. children.Select(c => c.Id)],
        InnerTypeNames = [.. children.Select(c => c.Type)],
        InnerPayloads = [.. children.Select(_ => JsonElement.Parse("{}"))],
        InnerStreamIds = [.. children.Select(_ => stream)],
        InnerCommitSequences = [.. children.Select((_, i) => (long?)(i + 1))],
      };
    }

    private static InboxWork _compositeFrom(Guid sourceServiceId) {
      var msgId = (Guid)TrackedGuid.New();
      return new InboxWork {
        MessageId = msgId,
        Envelope = new MessageEnvelope<JsonElement> {
          MessageId = MessageId.From(msgId),
          Payload = JsonElement.Parse("{}"),
          Hops = [],
          SourceServiceId = sourceServiceId,
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
        },
        MessageType = "System.Text.Json.JsonElement, System.Text.Json",
        StreamId = (Guid)TrackedGuid.New(),
        PartitionNumber = 1,
        Attempts = 0,
        Status = MessageProcessingStatus.Stored,
        Flags = WorkBatchOptions.None,
      };
    }

    private static long _returnedOwn(TestMeterFactory factory) =>
      ProbeMeterReader.ReadTotal(factory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME),
        "whizbang.composites.children_returned_own");

    /// <summary>
    /// The two shapes the issue found, in one consumer's answer: a composite's child under the id the consumer derived for
    /// it, and a plain event under this service's own id. Both are this service's types, so both are refused; the
    /// consumer's own event in the same answer is stored and reconciled as before.
    /// </summary>
    [Test]
    public async Task Redelivery_FromAConsumer_RefusesThisServicesOwnEvents_AChildUnderTheConsumersIdAndAPlainEventUnderItsOwnAsync() {
      var childUnderConsumersId = CompositeChildIdentity.ForChild((Guid)TrackedGuid.New(), 0, STEP_APPROVED);
      var ownEventUnderOwnId = (Guid)TrackedGuid.New();
      var consumersEvent = (Guid)TrackedGuid.New();
      var logger = new FakeLogger<InboxDispatchWorker>();
      using var h = _harness(_answer(_consumerService, (childUnderConsumersId, STEP_APPROVED), (ownEventUnderOwnId, SESSION_ENDED),
          (consumersEvent, NOTE_ADDED)), integrityOptions: _autoRepair, logger: logger, routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      var work = _compositeWork();
      await h.Inbox.WriteAsync(work, cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
      var (_, reconciled) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Select(c => c.MessageId).ToList()).IsEquivalentTo([consumersEvent])
        .Because("this service's own events are refused before they are stored, whatever id they arrive under");
      await Assert.That(reconciled).IsEquivalentTo([consumersEvent])
        .Because("a refused event is not the consumer's to reconcile");
      await Assert.That(_returnedOwn(h.MeterFactory)).IsEqualTo(2L);
      var refusal = logger.Collector.GetSnapshot().Single(r => r.Id.Id == RETURNED_OWN_EVENTS_REFUSED_EVENT_ID);
      await Assert.That(refusal.Level).IsEqualTo(LogLevel.Warning);
      await Assert.That(refusal.Message).Contains(_consumerService.ToString(), StringComparison.Ordinal)
        .Because("the refusal says from whom");
      await Assert.That(refusal.Message).Contains(childUnderConsumersId.ToString(), StringComparison.Ordinal)
        .Because("and names what was refused: the first event, its type, and how many");
      await Assert.That(refusal.Message).Contains(STEP_APPROVED, StringComparison.Ordinal);
      await Assert.That(refusal.Message).Contains("2 event(s)", StringComparison.Ordinal);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// An ordinary composite another service sends with this service's own events among its children: the children are
    /// filed under the composite's sender, so the owned ones are refused and the sender's own are stored.
    /// </summary>
    [Test]
    public async Task OrdinaryComposite_FromAnotherService_RefusesItsChildrenOfThisServicesTypesAsync() {
      using var h = _harness(new Composite(new StepApproved("a"), new NoteAdded("b")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Select(c => c.MessageType).ToList()).Count().IsEqualTo(1);
      await Assert.That(commit.NewInboxMessages!.Single().MessageType).Contains(nameof(NoteAdded), StringComparison.Ordinal);
      await Assert.That(_returnedOwn(h.MeterFactory)).IsEqualTo(1L);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// A composite this service sent, delivered back to it (a loopback, or a scheduled composite handled at its delivery),
    /// names this service as its origin: its children are this service's own and are stored as they were.
    /// </summary>
    [Test]
    public async Task OrdinaryComposite_AttributedToThisService_KeepsEveryChildAsync() {
      using var h = _harness(new Composite(new StepApproved("a"), new NoteAdded("b")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_localService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
      await Assert.That(_returnedOwn(h.MeterFactory)).IsEqualTo(0L);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// Without this service's own id a loopback cannot be told from another service's composite, so nothing is refused;
    /// the id is asked once and only when a child of an owned type arrives under an origin, never per composite of others.
    /// </summary>
    [Test]
    public async Task OrdinaryComposite_WhenThisServicesIdIsUnknown_KeepsEveryChild_AndTheIdIsAskedOnlyForAnOwnTypeAsync() {
      using var h = _harness(new Composite(new StepApproved("a"), new NoteAdded("b")), routing: _ownsOriginContracts());
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
      await Assert.That(h.Coordinator.LocalServiceIdAsks).IsEqualTo(1)
        .Because("an unknown id is asked again next time, never remembered as known");

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_OfOtherServicesTypesOnly_NeverAsksForThisServicesIdAsync() {
      using var h = _harness(new Composite(new NoteAdded("a"), new NoteAdded("b")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
      await Assert.That(h.Coordinator.LocalServiceIdAsks).IsEqualTo(0)
        .Because("the ordinary path pays nothing: no child is of this service's own types");

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_WithNoCoordinatorInTheScope_KeepsEveryChildAsync() {
      using var h = _harness(new Composite(new StepApproved("a")), withCoordinator: false, routing: _ownsOriginContracts());
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var request = await h.CommitChannel.First.Task.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(request.NewInboxMessages!.Count).IsEqualTo(1)
        .Because("with no store to ask, this service's id is unknown and nothing is refused");

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_TheLocalIdOnceKnown_IsAskedOnceAcrossCompositesAsync() {
      using var h = _harness(new Composite(new StepApproved("a"), new NoteAdded("b")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      _ = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var second = await h.Coordinator.Commit(2).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(second.NewInboxMessages!.Count).IsEqualTo(1);
      await Assert.That(h.Coordinator.LocalServiceIdAsks).IsEqualTo(1)
        .Because("a service's own id never changes, so a known one is kept");

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_AServiceThatOwnsNoDomain_KeepsEveryChild_AndNeverAsksForItsIdAsync() {
      using var h = _harness(new Composite(new StepApproved("a")), routing: new RoutingOptions());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(1).Because("a service that owns nothing writes nothing of its own");
      await Assert.That(h.Coordinator.LocalServiceIdAsks).IsEqualTo(0);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_WithNoOrigin_IsThisServicesOwn_AndNeverAsksForItsIdAsync() {
      using var h = _harness(new Composite(new StepApproved("a")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(Guid.Empty), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(1)
        .Because("a child with no origin is filed in this service's own lane, as the receive chain files it");
      await Assert.That(h.Coordinator.LocalServiceIdAsks).IsEqualTo(0);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_ACommandOfThisServicesNamespace_FromAnotherService_IsKeptAsync() {
      using var h = _harness(new Composite(new ApproveStep("a"), new StepApproved("b")), routing: _ownsOriginContracts());
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Single().MessageType).Contains(nameof(ApproveStep), StringComparison.Ordinal)
        .Because("another service may send this service a command of its own namespace; only its events are this service's alone");

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task OrdinaryComposite_WithoutTheCompositeMeter_StillRefusesAsync() {
      using var h = _harness(new Composite(new StepApproved("a"), new NoteAdded("b")), routing: _ownsOriginContracts(),
        compositeMetrics: false);
      h.Coordinator.LocalServiceId = _localService;
      using var cts = new CancellationTokenSource();
      await h.Worker.StartAsync(cts.Token);

      await h.Inbox.WriteAsync(_compositeFrom(_consumerService), cts.Token);
      var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(1);

      await cts.CancelAsync();
      await h.Worker.StopAsync(CancellationToken.None);
    }
  }
}
