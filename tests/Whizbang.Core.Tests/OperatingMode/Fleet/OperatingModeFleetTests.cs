// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: a fleet-wide request: every service in its scope authorizes and applies it under the precedence of a runtime
/// request, idempotent by request id and ordered by its fleet sequence, and reports what it did.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeFleetTests {
  private static RequestOperatingModeChange _request(
      string mode, long sequence, Guid? id = null, OperatingModeScope? scope = null, DateTimeOffset? expiresAt = null) =>
    new(mode, scope ?? OperatingModeScope.AllServices, "incident", "operator-1", id ?? Guid.NewGuid(), sequence, expiresAt);

  private sealed class AllowAll : IOperatingModeChangeAuthorizer {
    public ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) =>
      ValueTask.FromResult(OperatingModeAuthorization.Allow());
  }

  private sealed class RejectAll(string reason) : IOperatingModeChangeAuthorizer {
    public List<OperatingModeChangeContext> Asked { get; } = [];

    public ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) {
      Asked.Add(context);
      return ValueTask.FromResult(OperatingModeAuthorization.Reject(reason));
    }
  }

  [Test]
  public async Task RequestFleetAsync_TightensEveryService_AndEachEmitsOperatingModeChangedAsync() {
    var fleet = new FakeFleet();
    var billingEvents = new CollectingSink();
    var ordersEvents = new CollectingSink();
    var billing = Engines.Build(sink: billingEvents, service: "billing", channel: fleet);
    var orders = Engines.Build(sink: ordersEvents, service: "orders", channel: fleet);
    fleet.Members.AddRange([billing, orders]);

    var result = await billing.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "partner API returning corrupt data", "operator-1");

    await Assert.That(result.Published).IsTrue();
    await Assert.That(result.Local).IsNull();
    await Assert.That(result.TargetMode).IsEqualTo(ISOLATED);
    await Assert.That(fleet.Sent.Single().RequestId).IsEqualTo(result.RequestId);
    foreach (var (engine, sink, service) in new[] { (billing, billingEvents, "billing"), (orders, ordersEvents, "orders") }) {
      await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
      await Assert.That(engine.Current.ImposedBy).IsEqualTo(OperatingStateSource.Fleet);
      var requested = sink.Of<OperatingModeChangeRequested>().Single();
      await Assert.That(requested.RequestId).IsEqualTo(result.RequestId);
      await Assert.That(requested.FleetSequence).IsEqualTo(result.FleetSequence);
      await Assert.That(requested.Services).IsNull();
      var changed = sink.Of<OperatingModeChanged>().Single();
      await Assert.That(changed.Service).IsEqualTo(service);
      await Assert.That(changed.Instance).IsEqualTo(Engines.InstanceOf(service));
      await Assert.That(changed.StreamId).IsEqualTo(OperatingModeEventStreams.For(service));
      await Assert.That(changed.From).IsEqualTo(NORMAL);
      await Assert.That(changed.To).IsEqualTo(ISOLATED);
      await Assert.That(changed.Source).IsEqualTo(OperatingStateSource.Fleet);
      await Assert.That(changed.Actor).IsEqualTo("operator-1");
      await Assert.That(changed.Reason).IsEqualTo("partner API returning corrupt data");
      await Assert.That(changed.RequestId).IsEqualTo(result.RequestId);
      await Assert.That(changed.FleetSequence).IsEqualTo(result.FleetSequence);
      await Assert.That(changed.EffectiveCapabilities.Single(c => c.Capability == OperatingCapabilities.EXTERNAL).Outcome).IsEqualTo(CapabilityOutcome.Suppress);
      // Requested is reported before the change it led to.
      await Assert.That(sink.Events.IndexOf(requested)).IsLessThan(sink.Events.IndexOf(changed));
    }
  }

  [Test]
  public async Task RequestFleetAsync_WithoutATransport_AppliesToThisServiceAloneAsync() {
    var engine = Engines.Build();

    var result = await engine.RequestFleetAsync(READ_ONLY, OperatingModeScope.AllServices, "maintenance", "operator-1");

    await Assert.That(result.Published).IsFalse();
    await Assert.That(result.Local!.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(result.Local.Rejection).IsNull();
    await Assert.That(result.Local.Effective.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(engine.Mode).IsEqualTo(READ_ONLY);
  }

  [Test]
  public async Task RequestFleetAsync_SequenceIsPastEverySeenRequest_AndNeverBehindTheClockAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddMilliseconds(5_000));
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(store: store, time: time);

    var first = await engine.RequestFleetAsync(READ_ONLY, OperatingModeScope.AllServices, "maintenance", "operator-1");
    await Assert.That(first.FleetSequence).IsEqualTo(5_000);

    // The clock has not moved: the next is one past the last seen.
    var second = await engine.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1");
    await Assert.That(second.FleetSequence).IsEqualTo(5_001);

    // Another instance applied a far newer one: the next goes past it.
    store.Row = store.Row! with { FleetSequence = 90_000, Sequence = store.Row.Sequence + 1 };
    var third = await engine.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-2");
    await Assert.That(third.FleetSequence).IsEqualTo(90_001);
  }

  [Test]
  public async Task RequestFleetAsync_RefusesAnUnknownOrReservedMode_AndBadArgumentsAsync() {
    var engine = Engines.Build();

    await Assert.That(async () => await engine.RequestFleetAsync(STANDBY, OperatingModeScope.AllServices, "r", "a")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RequestFleetAsync(" ", OperatingModeScope.AllServices, "r", "a")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RequestFleetAsync(ISOLATED, null!, "r", "a")).Throws<ArgumentNullException>();
    await Assert.That(async () => await engine.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, " ", "a")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "r", " ")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.ApplyFleetRequestAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Scope_NamedServices_IncludesOnlyThoseServices_AllServicesEveryOneAsync() {
    var billingEvents = new CollectingSink();
    var billing = Engines.Build(sink: billingEvents, service: "billing");
    var orders = Engines.Build(service: "orders");
    var request = _request(ISOLATED, 10, scope: OperatingModeScope.Only("ORDERS"));

    var skipped = await billing.ApplyFleetRequestAsync(request);
    var applied = await orders.ApplyFleetRequestAsync(request);

    await Assert.That(skipped.Disposition).IsEqualTo(OperatingModeFleetDisposition.NotInScope);
    await Assert.That(billing.Mode).IsEqualTo(NORMAL);
    await Assert.That(billingEvents.Events).IsEmpty();
    await Assert.That(applied.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(orders.Mode).IsEqualTo(ISOLATED);
    await Assert.That(OperatingModeScope.AllServices.Includes("anything")).IsTrue();
    await Assert.That(() => OperatingModeScope.Only()).Throws<ArgumentException>();
    await Assert.That(() => OperatingModeScope.Only(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DefaultAuthorizer_AllowsTightening_RejectsLooseningAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(sink: events);

    var tightened = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));
    var loosened = await engine.ApplyFleetRequestAsync(_request(NORMAL, 11));

    await Assert.That(tightened.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(loosened.Disposition).IsEqualTo(OperatingModeFleetDisposition.Rejected);
    await Assert.That(loosened.Rejection).IsEqualTo(OperatingModeRejectionKind.Unauthorized);
    await Assert.That(loosened.Reason).Contains("rejects every loosening");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);

    var authorizer = new DefaultOperatingModeChangeAuthorizer();
    await Assert.That(async () => await authorizer.AuthorizeAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => OperatingModeAuthorization.Reject(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task AnAuthorizerThatAllowsLoosening_ReleasesWhatTheFleetImposedAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(sink: events, authorizer: new AllowAll());
    _ = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));

    var released = await engine.ApplyFleetRequestAsync(_request(NORMAL, 11));

    await Assert.That(released.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
    var last = events.Of<OperatingModeChanged>()[^1];
    await Assert.That(last.From).IsEqualTo(ISOLATED);
    await Assert.That(last.To).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task UnauthorizedRequest_EmitsChangeRejected_AndChangesNothingAsync() {
    var events = new CollectingSink();
    var store = new FakeOperatingStateStore();
    var authorizer = new RejectAll("only operators may change the mode");
    var engine = Engines.Build(store: store, sink: events, authorizer: authorizer);
    _ = await engine.EnsureResolvedAsync();
    var request = _request(ISOLATED, 10);

    var outcome = await engine.ApplyFleetRequestAsync(request);

    await Assert.That(outcome.Rejection).IsEqualTo(OperatingModeRejectionKind.Unauthorized);
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
    await Assert.That(store.Row).IsNull();
    var rejected = events.Of<OperatingModeChangeRejected>().Single();
    await Assert.That(rejected.RequestId).IsEqualTo(request.RequestId);
    await Assert.That(rejected.FleetSequence).IsEqualTo(10);
    await Assert.That(rejected.Kind).IsEqualTo(OperatingModeRejectionKind.Unauthorized);
    await Assert.That(rejected.Reason).IsEqualTo("only operators may change the mode");
    await Assert.That(events.Of<OperatingModeChanged>()).IsEmpty();
    await Assert.That(store.History).Contains("Fleet:Normal->Normal:operator-1");
    // The authorizer was shown what applying it would do.
    var context = authorizer.Asked.Single();
    await Assert.That(context.IsTightening).IsTrue();
    await Assert.That(context.Proposed.Mode).IsEqualTo(ISOLATED);
    await Assert.That(context.Current.Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task StaleRequest_WithALowerFleetSequence_IsIgnoredAndRecordedAsync() {
    var events = new CollectingSink();
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(store: store, sink: events, authorizer: new AllowAll());
    _ = await engine.EnsureResolvedAsync();
    _ = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 20));

    // A late redelivery of an older "release" must not undo the newer isolation.
    var stale = await engine.ApplyFleetRequestAsync(_request(NORMAL, 19));

    await Assert.That(stale.Rejection).IsEqualTo(OperatingModeRejectionKind.Stale);
    await Assert.That(stale.Reason).Contains("is not higher than the last one applied here (20)");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(events.Of<OperatingModeChangeRejected>().Single().Kind).IsEqualTo(OperatingModeRejectionKind.Stale);
    await Assert.That(store.History.Count(h => h.StartsWith("Fleet:Isolated->Isolated", StringComparison.Ordinal))).IsEqualTo(1);
  }

  [Test]
  public async Task DuplicateRequestId_IsAppliedOnceAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(sink: events);
    var request = _request(ISOLATED, 10);

    var first = await engine.ApplyFleetRequestAsync(request);
    var again = await engine.ApplyFleetRequestAsync(request);

    await Assert.That(first.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(again.Disposition).IsEqualTo(OperatingModeFleetDisposition.Duplicate);
    await Assert.That(events.Of<OperatingModeChanged>()).Count().IsEqualTo(1);
    await Assert.That(events.Of<OperatingModeChangeRequested>()).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ARaceLostAtTheDatabase_IsRejectedAsStaleAsync() {
    var store = new FakeOperatingStateStore { RacedFleetSequence = 50 };
    var engine = Engines.Build(store: store);
    _ = await engine.EnsureResolvedAsync();

    var outcome = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));

    await Assert.That(outcome.Rejection).IsEqualTo(OperatingModeRejectionKind.Stale);
    await Assert.That(outcome.Reason).Contains("at least as new");
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
  }

  /// <summary>Applies a newer request while the one it was asked about waits, as a concurrent delivery would.</summary>
  private sealed class OvertakingAuthorizer(Func<OperatingStateEngine> engine, RequestOperatingModeChange newer) : IOperatingModeChangeAuthorizer {
    private bool _done;

    public async ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) {
      if (!_done) {
        _done = true;
        _ = await engine().ApplyFleetRequestAsync(newer, cancellationToken);
      }
      return OperatingModeAuthorization.Allow();
    }
  }

  [Test]
  public async Task WithoutADatabase_TheInstanceDecidesTheRaceUnderTheTransitionLockAsync() {
    OperatingStateEngine? engine = null;
    var newer = _request(READ_ONLY, 11);
    var events = new CollectingSink();
    engine = Engines.Build(sink: events, authorizer: new OvertakingAuthorizer(() => engine!, newer));

    var outcome = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));

    await Assert.That(outcome.Rejection).IsEqualTo(OperatingModeRejectionKind.Stale);
    await Assert.That(engine.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(events.Of<OperatingModeChanged>().Single().RequestId).IsEqualTo(newer.RequestId);
  }

  [Test]
  public async Task FleetRequest_CannotSetAModeLooserThanConfiguration_OrTheFenceAsync() {
    var configured = Engines.Build(TestOptionsMonitor.Of(ISOLATED), authorizer: new AllowAll());

    var looser = await configured.ApplyFleetRequestAsync(_request(READ_ONLY, 10));

    await Assert.That(looser.Rejection).IsEqualTo(OperatingModeRejectionKind.LoosensPastASourceItDoesNotOwn);
    await Assert.That(looser.Reason).Contains("the configured mode (Isolated)");

    // A release is applied, but it lifts only what a runtime or fleet request imposed: configuration still holds.
    var events = new CollectingSink();
    var released = Engines.Build(TestOptionsMonitor.Of(ISOLATED), sink: events, authorizer: new AllowAll());
    var release = await released.ApplyFleetRequestAsync(_request(NORMAL, 11));
    await Assert.That(release.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(released.Mode).IsEqualTo(ISOLATED);
    var changed = events.Of<OperatingModeChanged>().Single();
    await Assert.That(changed.From).IsEqualTo(ISOLATED);
    await Assert.That(changed.To).IsEqualTo(ISOLATED);

    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(Guid.NewGuid(), new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var fenced = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(bindings, new FakeBrokerMarker()), authorizer: new AllowAll());
    _ = await fenced.EnsureResolvedAsync();

    var pastFence = await fenced.ApplyFleetRequestAsync(_request(READ_ONLY, 12));

    await Assert.That(pastFence.Rejection).IsEqualTo(OperatingModeRejectionKind.LoosensPastASourceItDoesNotOwn);
    await Assert.That(pastFence.Reason).Contains("the environment fence (Isolated)");
  }

  [Test]
  public async Task UnknownMode_AndAVetoedLoosening_AreRejectedAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var veto = new LoggingParticipant("app", log, () => engine!, OperatingModeVote.Veto("exports pending"));
    engine = Engines.Build(participants: [veto], authorizer: new AllowAll());

    var unknown = await engine.ApplyFleetRequestAsync(_request(STANDBY, 10));
    await Assert.That(unknown.Rejection).IsEqualTo(OperatingModeRejectionKind.UnknownMode);

    _ = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 11));
    var vetoed = await engine.ApplyFleetRequestAsync(_request(NORMAL, 12));

    await Assert.That(vetoed.Rejection).IsEqualTo(OperatingModeRejectionKind.Vetoed);
    await Assert.That(vetoed.Reason).IsEqualTo("exports pending");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
  }

  [Test]
  public async Task FleetRequest_WithExpiresAt_ReleasesItselfAtExpiryAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new FakeOperatingStateStore();
    var events = new CollectingSink();
    var engine = Engines.Build(store: store, time: time, sink: events);
    _ = await engine.EnsureResolvedAsync();
    var request = _request(ISOLATED, 10, expiresAt: time.GetUtcNow().AddMinutes(30));

    _ = await engine.ApplyFleetRequestAsync(request);
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    var expired = store.WhenHistory("expiry");

    time.Advance(TimeSpan.FromMinutes(30));
    await expired;

    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
    await Assert.That(store.History).Contains("Fleet:Isolated->Normal:expiry");
    var last = events.Of<OperatingModeChanged>()[^1];
    await Assert.That(last.To).IsEqualTo(NORMAL);
    await Assert.That(last.Actor).IsEqualTo("expiry");
    await Assert.That(last.RequestId).IsEqualTo(request.RequestId);
  }

  [Test]
  public async Task AnExpiredRequest_ImposesNothing_AndArmsNoTimerAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddHours(1));
    var engine = Engines.Build(time: time);

    var outcome = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10, expiresAt: DateTimeOffset.UnixEpoch));

    await Assert.That(outcome.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
    engine.Dispose();
  }

  [Test]
  public async Task ALocalRelease_KeepsTheFleetSequence_SoAnOlderFleetRequestStaysStaleAsync() {
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(store: store);
    _ = await engine.EnsureResolvedAsync();
    var fleet = _request(ISOLATED, 100);
    _ = await engine.ApplyFleetRequestAsync(fleet);

    var released = await engine.ReleaseAsync(fleet.RequestId, "incident over", "operator-1");
    await Assert.That(released.Accepted).IsTrue();
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);

    var older = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 50));
    await Assert.That(older.Rejection).IsEqualTo(OperatingModeRejectionKind.Stale);

    // A local tightening keeps it too.
    _ = await engine.RequestAsync(READ_ONLY, "maintenance", "operator-1");
    await Assert.That(store.Row!.FleetSequence).IsEqualTo(100);
    await Assert.That(store.Row.FleetRequestId).IsEqualTo(fleet.RequestId);
  }

  [Test]
  public async Task AnotherInstance_ReportsAFleetRequestItLearnsFromTheDatabase_EvenWhenItsModeStaysAsync() {
    var store = new FakeOperatingStateStore();
    var receiver = Engines.Build(store: store, service: "billing");
    var peerEvents = new CollectingSink();
    var peer = Engines.Build(TestOptionsMonitor.Of(ISOLATED), store: store, sink: peerEvents, service: "billing");
    _ = await receiver.EnsureResolvedAsync();
    _ = await peer.EnsureResolvedAsync();
    var request = _request(ISOLATED, 10);

    _ = await receiver.ApplyFleetRequestAsync(request);
    _ = await peer.RefreshAsync();

    var changed = peerEvents.Of<OperatingModeChanged>().Single();
    await Assert.That(changed.From).IsEqualTo(ISOLATED);
    await Assert.That(changed.To).IsEqualTo(ISOLATED);
    await Assert.That(changed.Source).IsEqualTo(OperatingStateSource.Fleet);
    await Assert.That(changed.RequestId).IsEqualTo(request.RequestId);
    await Assert.That(peer.Current.Impositions.Any(i => i.Source == OperatingStateSource.Fleet)).IsTrue();
  }

  private sealed class SilentRefusal : IOperatingModeChangeAuthorizer {
    public ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) =>
      ValueTask.FromResult(default(OperatingModeAuthorization));
  }

  [Test]
  public async Task ARefusalWithoutAReason_IsReportedAsNotAuthorizedAsync() {
    var engine = Engines.Build(authorizer: new SilentRefusal());

    var outcome = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));

    await Assert.That(outcome.Rejection).IsEqualTo(OperatingModeRejectionKind.Unauthorized);
    await Assert.That(outcome.Reason).IsEqualTo("not authorized");
  }

  [Test]
  public async Task OnARestoredCopy_AFleetRequestAsTightAsTheFence_IsAppliedAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(Guid.NewGuid(), new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(), Engines.Fence(bindings, new FakeBrokerMarker()));
    _ = await engine.EnsureResolvedAsync();

    var outcome = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10));

    await Assert.That(outcome.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
  }

  [Test]
  public async Task WithoutADatabase_AnExpiryReleasesTheRequest_AndDisposingDisarmsAPendingOneAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var engine = Engines.Build(time: time);
    _ = await engine.ApplyFleetRequestAsync(_request(ISOLATED, 10, expiresAt: time.GetUtcNow().AddMinutes(5)));
    var released = engine.WhenAllowedAsync(OperatingCapabilities.EXTERNAL);

    time.Advance(TimeSpan.FromMinutes(5));

    await Assert.That((await released).Mode).IsEqualTo(NORMAL);

    var pending = Engines.Build(time: time);
    _ = await pending.ApplyFleetRequestAsync(_request(ISOLATED, 10, expiresAt: time.GetUtcNow().AddMinutes(5)));
    pending.Dispose();
    time.Advance(TimeSpan.FromMinutes(5));
    await Assert.That(pending.Mode).IsEqualTo(ISOLATED);
  }

  /// <summary>A controller that implements only what it must, so the interface's own overload is what runs.</summary>
  private sealed class MinimalController : IOperatingModeController {
    public (string Mode, DateTimeOffset? ExpiresAt)? Asked { get; private set; }

    public Task<OperatingModeRequestResult> RequestAsync(string mode, string reason, string actor, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<OperatingModeRequestResult> ReleaseAsync(Guid requestId, string reason, string actor, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<OperatingStateSnapshot> RebindEnvironmentAsync(string reason, string actor, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<OperatingModeFleetRequestResult> RequestFleetAsync(
        string mode, OperatingModeScope scope, string reason, string actor, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default) {
      Asked = (mode, expiresAt);
      return Task.FromResult(new OperatingModeFleetRequestResult(Guid.Empty, 1, mode, Published: true, Local: null));
    }
  }

  [Test]
  public async Task RequestFleetAsync_WithoutAnExpiry_IsTheRequestWithNoneAsync() {
    var controller = new MinimalController();

    _ = await ((IOperatingModeController)controller).RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1");

    await Assert.That(controller.Asked!.Value.Mode).IsEqualTo(ISOLATED);
    await Assert.That(controller.Asked!.Value.ExpiresAt).IsNull();
  }
}
