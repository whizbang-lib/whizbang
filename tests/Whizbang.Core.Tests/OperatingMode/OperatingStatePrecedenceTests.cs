// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.CapabilityOutcome;
using static Whizbang.Core.OperatingMode.OperatingModes;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: precedence. The effective state is the most restrictive of every source; configuration is the floor no
/// runtime request loosens; a runtime restriction is lifted only by its release; a fence verdict only by a rebind. The
/// table is exhaustive over configuration (Normal, ReadOnly, Isolated) x runtime (none, Normal, ReadOnly, Isolated) x
/// fence (same place, restored copy on the source's broker), with each row's expected outcomes written out.
/// </summary>
[Category("OperatingMode")]
public class OperatingStatePrecedenceTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private const string NONE = "none";

  private static (OperatingStateEngine Engine, FakeBindingStore Bindings, FakeOperatingStateStore Store) _build(
      string configured, string runtime, bool restored, TestOptionsMonitor? options = null) {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = restored ? "db.restored" : "db.example",
    };
    var store = new FakeOperatingStateStore();
    if (runtime != NONE) {
      store.Row = Engines.Row(runtime, 4, _bound);
    }
    var engine = Engines.Build(options ?? TestOptionsMonitor.Of(configured, "env-a"), store,
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = _bound }));
    return (engine, bindings, store);
  }

  [Test]
  //          config     runtime    restored  mode       relay  consume  commands  schedules  external
  [Arguments(NORMAL, NONE, false, NORMAL, Allow, Allow, Allow, Allow, Allow)]
  [Arguments(NORMAL, NORMAL, false, NORMAL, Allow, Allow, Allow, Allow, Allow)]
  [Arguments(NORMAL, READ_ONLY, false, READ_ONLY, Hold, Allow, Deny, Hold, Allow)]
  [Arguments(NORMAL, ISOLATED, false, ISOLATED, Allow, Allow, Allow, Hold, Suppress)]
  [Arguments(READ_ONLY, NONE, false, READ_ONLY, Hold, Allow, Deny, Hold, Allow)]
  [Arguments(READ_ONLY, NORMAL, false, READ_ONLY, Hold, Allow, Deny, Hold, Allow)]
  [Arguments(READ_ONLY, READ_ONLY, false, READ_ONLY, Hold, Allow, Deny, Hold, Allow)]
  [Arguments(READ_ONLY, ISOLATED, false, ISOLATED, Hold, Allow, Deny, Hold, Suppress)]
  [Arguments(ISOLATED, NONE, false, ISOLATED, Allow, Allow, Allow, Hold, Suppress)]
  [Arguments(ISOLATED, NORMAL, false, ISOLATED, Allow, Allow, Allow, Hold, Suppress)]
  [Arguments(ISOLATED, READ_ONLY, false, ISOLATED, Hold, Allow, Deny, Hold, Suppress)]
  [Arguments(ISOLATED, ISOLATED, false, ISOLATED, Allow, Allow, Allow, Hold, Suppress)]
  // A restored copy on the source's broker: the fence forces Isolated, the broker is never fenced, and the restored
  // runtime row is ignored.
  [Arguments(NORMAL, NONE, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(NORMAL, NORMAL, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(NORMAL, READ_ONLY, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(NORMAL, ISOLATED, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(READ_ONLY, NONE, true, ISOLATED, Hold, Hold, Deny, Hold, Suppress)]
  [Arguments(READ_ONLY, NORMAL, true, ISOLATED, Hold, Hold, Deny, Hold, Suppress)]
  [Arguments(READ_ONLY, READ_ONLY, true, ISOLATED, Hold, Hold, Deny, Hold, Suppress)]
  [Arguments(READ_ONLY, ISOLATED, true, ISOLATED, Hold, Hold, Deny, Hold, Suppress)]
  [Arguments(ISOLATED, NONE, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(ISOLATED, NORMAL, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(ISOLATED, READ_ONLY, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  [Arguments(ISOLATED, ISOLATED, true, ISOLATED, Hold, Hold, Allow, Hold, Suppress)]
  public async Task EffectiveState_IsTheMostRestrictiveOfConfigRuntimeAndFenceAsync(
      string configured, string runtime, bool restored, string mode,
      CapabilityOutcome relay, CapabilityOutcome consume, CapabilityOutcome commands, CapabilityOutcome schedules, CapabilityOutcome external) {
    var (engine, _, _) = _build(configured, runtime, restored);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(mode);
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(relay);
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(consume);
    await Assert.That(state.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(commands);
    await Assert.That(state.Outcome(OperatingCapabilities.SCHEDULES)).IsEqualTo(schedules);
    await Assert.That(state.Outcome(OperatingCapabilities.EXTERNAL)).IsEqualTo(external);
  }

  [Test]
  public async Task RuntimeRequest_TightensEveryInstance_AndOnlyItsReleaseLiftsItAsync() {
    var (engine, _, store) = _build(NORMAL, NONE, restored: false);
    _ = await engine.EnsureResolvedAsync();

    var isolate = await engine.RequestAsync("isolated", "incident containment", "operator-1");
    await Assert.That(isolate.Accepted).IsTrue();
    await Assert.That(isolate.RequestId).IsNotEqualTo(Guid.Empty);
    await Assert.That(isolate.Effective.Mode).IsEqualTo(ISOLATED);
    await Assert.That(isolate.Effective.ImposedBy).IsEqualTo(OperatingStateSource.Runtime);
    await Assert.That(store.Row!.RequestId).IsEqualTo(isolate.RequestId);
    await Assert.That(store.Row.BindingId).IsEqualTo(_bound);
    await Assert.That(store.Row.Sequence).IsEqualTo(1);

    // A request for a looser mode is not a release.
    var loosen = await engine.RequestAsync(NORMAL, "try to loosen", "operator-2");
    await Assert.That(loosen.Accepted).IsFalse();
    await Assert.That(loosen.RequestId).IsEqualTo(Guid.Empty);
    await Assert.That(loosen.Rejection).Contains("WHIZ709");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);

    // Releasing another request changes nothing.
    var wrong = await engine.ReleaseAsync(Guid.Parse("55555555-5555-4555-8555-555555555555"), "not mine", "operator-2");
    await Assert.That(wrong.Accepted).IsFalse();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);

    var released = await engine.ReleaseAsync(isolate.RequestId, "incident over", "operator-1");
    await Assert.That(released.Accepted).IsTrue();
    await Assert.That(released.Effective.Mode).IsEqualTo(NORMAL);
    await Assert.That(store.Row!.Mode).IsEqualTo(NORMAL);
    await Assert.That(store.History).IsEquivalentTo(["Runtime:Isolated:operator-1", "Runtime:Normal:operator-1"]);

    // Released already: a second release is refused.
    await Assert.That((await engine.ReleaseAsync(isolate.RequestId, "again", "operator-1")).Accepted).IsFalse();
  }

  [Test]
  public async Task RuntimeRequest_CannotLoosenPastConfig_AndIsRejectedAsync() {
    var (engine, _, store) = _build(ISOLATED, NONE, restored: false);
    _ = await engine.EnsureResolvedAsync();

    // ReadOnly lets external effects through, which Isolated (the configured floor) suppresses.
    var readOnly = await engine.RequestAsync(READ_ONLY, "maintenance", "operator-1");
    var normal = await engine.RequestAsync(NORMAL, "lift it", "operator-1");

    await Assert.That(readOnly.Accepted).IsFalse();
    await Assert.That(readOnly.Rejection).Contains("WHIZ709").And.Contains("configured");
    await Assert.That(normal.Accepted).IsFalse();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(store.History).IsEmpty();
  }

  [Test]
  public async Task ConfigReloadToNormal_DoesNotLiftARuntimeIsolationAsync() {
    var options = TestOptionsMonitor.Of(READ_ONLY, "env-a");
    var (engine, _, _) = _build(READ_ONLY, NONE, restored: false, options);
    _ = await engine.EnsureResolvedAsync();
    _ = await engine.RequestAsync("readonly", "hold it", "operator-1");

    options.Set(new OperatingModeOptions { Mode = NORMAL, EnvironmentId = "env-a" });

    await Assert.That(engine.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(engine.Current.ImposedBy).IsEqualTo(OperatingStateSource.Runtime);
  }

  [Test]
  public async Task SettingNormalOnARestoredCopy_StaysIsolated_UntilRebindAsync() {
    var (engine, bindings, store) = _build(NORMAL, NONE, restored: true);
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(engine.Current.ImposedBy).IsEqualTo(OperatingStateSource.Fence);

    var rebound = await engine.RebindEnvironmentAsync("promoted after failover", "operator-1");

    await Assert.That(rebound.Mode).IsEqualTo(NORMAL);
    await Assert.That(rebound.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(rebound.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();
    await Assert.That(bindings.Rebinds).Count().IsEqualTo(1);
    await Assert.That(store.History).Contains("Fence:Isolated->Normal:operator-1");
  }

  [Test]
  public async Task RestoreDetected_IgnoresThePersistedRuntimeStateAsync() {
    // The source's last runtime decision (ReadOnly) comes back with the copy; it is history, not a source.
    var (engine, _, _) = _build(NORMAL, READ_ONLY, restored: true);
    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Impositions.Any(i => i.Source == OperatingStateSource.Runtime)).IsFalse();
    await Assert.That(state.Can(OperatingCapabilities.COMMANDS_ACCEPT)).IsTrue();

    // A rebind starts a new binding: the old row still does not apply.
    var rebound = await engine.RebindEnvironmentAsync("drill bubble", "operator-1");
    await Assert.That(rebound.Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task MissingOperatingMode_IsNormal_AndTheFenceStillIsolatesARestoredCopyAsync() {
    var (engine, _, _) = _build(NORMAL, NONE, restored: true, TestOptionsMonitor.Of(environmentId: "env-a"));
    await Assert.That(engine.Current.Impositions.Single().Mode).IsEqualTo(NORMAL);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
  }

  [Test]
  public async Task ARuntimeRowWithNoBinding_IsHonoredInItsPlaceAsync() {
    var (engine, _, store) = _build(NORMAL, NONE, restored: false);
    store.Row = Engines.Row(READ_ONLY, 1, null);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(READ_ONLY);
  }

  [Test]
  // restored, the binding the row was requested under, whether it applies
  [Arguments(false, "none", true)]
  [Arguments(false, "bound", true)]
  [Arguments(false, "provisional", false)]
  [Arguments(false, "other", false)]
  [Arguments(true, "none", false)]
  [Arguments(true, "bound", false)]
  [Arguments(true, "provisional", true)]
  [Arguments(true, "other", false)]
  public async Task ARuntimeRow_AppliesOnlyUnderTheBindingActiveHere_AnythingElseIsHistoryAsync(
      bool restored, string requestedUnder, bool applies) {
    // In its place the active binding is the recorded one, and a row with no binding predates the fence. On a restored
    // copy running on its own broker the active binding is the copy's provisional one: the source's rows, and rows
    // with no binding, came back with the restore.
    var provisional = Guid.Parse("66666666-6666-4666-8666-666666666666");
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = restored ? "db.restored" : "db.example",
    };
    if (restored) {
      bindings.Provisionals.Add(new EnvironmentBinding(
        provisional, new EnvironmentIdentity("db.restored", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "copy"));
    }
    Guid? rowBinding = requestedUnder switch {
      "bound" => _bound,
      "provisional" => provisional,
      "other" => Guid.Parse("77777777-7777-4777-8777-777777777777"),
      _ => null,
    };
    var store = new FakeOperatingStateStore { Row = Engines.Row(READ_ONLY, 4, rowBinding) };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), store,
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = restored ? provisional : _bound }));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Fence!.Verdict).IsEqualTo(restored ? EnvironmentFenceVerdict.RestoredCopy : EnvironmentFenceVerdict.Match);
    await Assert.That(state.Fence.ActiveBindingId).IsEqualTo(restored ? provisional : _bound);
    await Assert.That(state.BrokerFenced).IsTrue();
    await Assert.That(state.Impositions.Any(i => i.Source == OperatingStateSource.Runtime)).IsEqualTo(applies);
    await Assert.That(state.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(applies ? Deny : Allow);
  }

  [Test]
  public async Task Isolated_OnAFencedBroker_RelaysAndConsumes_OnAnyOtherBroker_HoldsAsync() {
    var (fenced, _, _) = _build(ISOLATED, NONE, restored: false);
    var onFenced = await fenced.EnsureResolvedAsync();
    await Assert.That(onFenced.BrokerFenced).IsTrue();
    await Assert.That(onFenced.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();
    await Assert.That(onFenced.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsTrue();
    await Assert.That(onFenced.Can(OperatingCapabilities.PROVISIONING)).IsTrue();
    await Assert.That(onFenced.Outcome(OperatingCapabilities.PROVISIONING_RECREATE)).IsEqualTo(Deny);

    // Without an environment id the broker cannot be shown to belong here.
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", null), DateTimeOffset.UnixEpoch, "first"),
    };
    var unverified = Engines.Build(TestOptionsMonitor.Of(ISOLATED), new FakeOperatingStateStore(),
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = _bound }, environmentId: null));
    var onUnverified = await unverified.EnsureResolvedAsync();
    await Assert.That(onUnverified.BrokerFenced).IsFalse();
    await Assert.That(onUnverified.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(Hold);
    await Assert.That(onUnverified.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(Hold);
  }

  [Test]
  public async Task ARestoredCopyOnItsOwnBroker_RelaysInsideItAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(TestOptionsMonitor.Of(ISOLATED, "env-a"), store, Engines.Fence(bindings, new FakeBrokerMarker()));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(state.BrokerFenced).IsTrue();
    await Assert.That(state.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();

    // A runtime request on the copy is persisted under its provisional binding and applies.
    var request = await engine.RequestAsync(ISOLATED, "hold it in place", "operator-1");
    await Assert.That(request.Accepted).IsTrue();
    await Assert.That(store.Row!.BindingId).IsEqualTo(state.Fence.Provisional!.BindingId);
    await Assert.That(engine.Current.Impositions.Any(i => i.Source == OperatingStateSource.Runtime)).IsTrue();
  }

  [Test]
  public async Task ProtectedNamespace_AnotherEnvironmentsBroker_HoldsMessagingInEveryModeAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a", new ProtectedNamespace("BUS.example", "production")),
      new FakeOperatingStateStore(), Engines.Fence(bindings, new FakeBrokerMarker { Marker = _bound }));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.BrokerProtected).IsTrue();
    await Assert.That(state.BrokerFenced).IsFalse();
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(Hold);
    await Assert.That(state.Outcome(OperatingCapabilities.PROVISIONING)).IsEqualTo(Hold);
  }

  [Test]
  public async Task ProtectedNamespace_TheOwnerRunsInAnyMode_ARestoredCopyOfTheOwnerDoesNotAsync() {
    var owner = new ProtectedNamespace("bus.example", "env-a");
    var (isolatedOwner, _, _) = _build(ISOLATED, NONE, restored: false, TestOptionsMonitor.Of(ISOLATED, "env-a", owner));
    var ownerState = await isolatedOwner.EnsureResolvedAsync();
    await Assert.That(ownerState.BrokerProtected).IsFalse();
    await Assert.That(ownerState.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsTrue();

    var (copy, _, _) = _build(NORMAL, NONE, restored: true, TestOptionsMonitor.Of(NORMAL, "env-a", owner));
    var copyState = await copy.EnsureResolvedAsync();
    await Assert.That(copyState.BrokerProtected).IsTrue();
  }

  [Test]
  public async Task ForeignBroker_IsolatesAndHoldsAllMessaging_ButHonorsItsOwnRuntimeRowsAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var store = new FakeOperatingStateStore { Row = Engines.Row(READ_ONLY, 2, _bound) };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), store,
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = Guid.Parse("33333333-3333-4333-8333-333333333333") }));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.ForeignBroker);
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(Hold);
    await Assert.That(state.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(Hold);
    await Assert.That(state.Can(OperatingCapabilities.PROVISIONING)).IsFalse();
    // The database is in its place, so its own runtime decision still applies.
    await Assert.That(state.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(Deny);
  }

  [Test]
  public async Task BeforeResolution_MessagingAndSchedulesAreHeld_OtherCapabilitiesAreNotAsync() {
    var (engine, _, _) = _build(NORMAL, NONE, restored: false);

    await Assert.That(engine.Current.IsResolved).IsFalse();
    await Assert.That(engine.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(Hold);
    await Assert.That(engine.Outcome(OperatingCapabilities.SCHEDULES)).IsEqualTo(Hold);
    await Assert.That(engine.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(Allow);
    await Assert.That(engine.Outcome(OperatingCapabilities.EXTERNAL)).IsEqualTo(Allow);
  }

  [Test]
  public async Task NothingToResolve_IsResolvedFromTheStart_AndNormalRunsAsAlwaysAsync() {
    var engine = Engines.Build();

    await Assert.That(engine.NeedsResolution).IsFalse();
    await Assert.That(engine.Current.IsResolved).IsTrue();
    await Assert.That(engine.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();
    await Assert.That(await engine.EnsureResolvedAsync()).IsSameReferenceAs(engine.Current);
  }

  [Test]
  public async Task IsolatedWithoutAFence_HoldsMessaging_SafeDefaultAsync() {
    // No database means no binding, so no broker can be shown to belong to this environment.
    var engine = Engines.Build(TestOptionsMonitor.Of(ISOLATED));

    await Assert.That(engine.Outcome(OperatingCapabilities.MESSAGING_RELAY)).IsEqualTo(Hold);
    await Assert.That(engine.Outcome(OperatingCapabilities.COMMANDS_ACCEPT)).IsEqualTo(Allow);
  }

  [Test]
  public async Task Restrictiveness_IsComputedPerCapability_NotFromTheModeNameAsync() {
    // A custom mode named to sound harmless but based on Isolated ranks with Isolated, and its cells decide outcomes.
    var options = TestOptionsMonitor.Of(NORMAL, "env-a");
    options.CurrentValue.Modes["Gentle"] = new OperatingModeDefinition { BasedOn = ISOLATED };
    var (engine, _, _) = _build(NORMAL, NONE, restored: false, options);
    _ = await engine.EnsureResolvedAsync();

    var result = await engine.RequestAsync("Gentle", "custom", "operator-1");

    await Assert.That(result.Accepted).IsTrue();
    await Assert.That(engine.Mode).IsEqualTo("Gentle");
    await Assert.That(engine.Outcome(OperatingCapabilities.EXTERNAL)).IsEqualTo(Suppress);

    var (tie, _, _) = _build(ISOLATED, ISOLATED, restored: false);
    var tied = await tie.EnsureResolvedAsync();
    await Assert.That(tied.ImposedBy).IsEqualTo(OperatingStateSource.Configuration);
    await Assert.That(tied.Reason).Contains("configured");
  }

  [Test]
  public async Task UnknownOrReservedMode_IsRefusedAtStart_AndAtRuntimeAsync() {
    await Assert.That(() => Engines.Build(TestOptionsMonitor.Of(STANDBY))).Throws<InvalidOperationException>();
    await Assert.That(() => Engines.Build(TestOptionsMonitor.Of("Bogus"))).Throws<InvalidOperationException>();

    var engine = Engines.Build();
    await Assert.That(async () => await engine.RequestAsync("Bogus", "why", "who")).Throws<ArgumentException>();
  }
}
