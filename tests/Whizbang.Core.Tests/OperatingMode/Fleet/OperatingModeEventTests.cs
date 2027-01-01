// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: the events every service emits on every transition, including the report at start, and on what the
/// environment fence finds and a rebind.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeEventTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");

  private static FakeBindingStore _restored() => new() {
    Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    Host = "db.restored",
  };

  [Test]
  public async Task EveryTransition_IncludingStartup_EmitsOperatingModeChangedAsync() {
    var events = new CollectingSink();
    var options = TestOptionsMonitor.Of();
    var engine = Engines.Build(options, store: new FakeOperatingStateStore(), sink: events);

    // The resolution itself is not reported as a transition; the report at start is.
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(events.Events).IsEmpty();
    await engine.AnnounceAsync();
    var startup = events.Of<OperatingModeChanged>().Single();
    await Assert.That(startup.From).IsNull();
    await Assert.That(startup.To).IsEqualTo(NORMAL);
    await Assert.That(startup.Source).IsEqualTo(OperatingStateSource.Configuration);
    await Assert.That(startup.Actor).IsEqualTo("configuration");
    await Assert.That(startup.RequestId).IsNull();
    await Assert.That(startup.FleetSequence).IsEqualTo(0);

    var request = await engine.RequestAsync(READ_ONLY, "maintenance", "operator-1");
    var runtime = events.Of<OperatingModeChanged>()[^1];
    await Assert.That(runtime.From).IsEqualTo(NORMAL);
    await Assert.That(runtime.To).IsEqualTo(READ_ONLY);
    await Assert.That(runtime.Source).IsEqualTo(OperatingStateSource.Runtime);
    await Assert.That(runtime.RequestId).IsEqualTo(request.RequestId);
    await Assert.That(runtime.Actor).IsEqualTo("operator-1");
    await Assert.That(runtime.EffectiveCapabilities.Single(c => c.Capability == OperatingCapabilities.COMMANDS_ACCEPT).Outcome).IsEqualTo(CapabilityOutcome.Deny);

    options.Set(new OperatingModeOptions { Mode = ISOLATED });
    var reloaded = await _nextAsync(events, 3);
    await Assert.That(reloaded.Source).IsEqualTo(OperatingStateSource.Configuration);
    await Assert.That(reloaded.To).IsEqualTo(ISOLATED);
    await Assert.That(reloaded.RequestId).IsNull();
  }

  private static async Task<OperatingModeChanged> _nextAsync(CollectingSink events, int count) {
    await events.WhenAsync(all => all.OfType<OperatingModeChanged>().Count() >= count);
    return events.Of<OperatingModeChanged>()[count - 1];
  }

  [Test]
  public async Task AFailingSink_DoesNotStopTheTransitionAsync() {
    var events = new CollectingSink { Failure = new InvalidOperationException("sink down") };
    var engine = Engines.Build(sink: events);

    var result = await engine.RequestAsync(ISOLATED, "drill", "operator-1");

    await Assert.That(result.Accepted).IsTrue();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(events.Of<OperatingModeChanged>()).Count().IsEqualTo(1);
  }

  [Test]
  public async Task WithoutSinksOrIdentity_NothingIsEmitted_AndTheServiceIsUnnamedAsync() {
    var engine = new OperatingStateEngine(TestOptionsMonitor.Of(), [], null, null, [], null, null, null, null, null, null);
    var silent = await engine.ApplyFleetRequestAsync(new RequestOperatingModeChange(
      ISOLATED, OperatingModeScope.Only("unnamed"), "r", "a", Guid.NewGuid(), 1, null));

    await Assert.That(silent.Disposition).IsEqualTo(OperatingModeFleetDisposition.Applied);
    await engine.AnnounceAsync();
  }

  [Test]
  public async Task FenceDetection_EmitsEnvironmentRestoreDetectedAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(_restored(), new FakeBrokerMarker { Marker = _bound }), sink: events);

    _ = await engine.EnsureResolvedAsync();

    var detected = events.Of<EnvironmentRestoreDetected>().Single();
    await Assert.That(detected.Outcome).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(detected.RecordedBindingId).IsEqualTo(_bound);
    await Assert.That(detected.Recorded).Contains("'db.example'");
    await Assert.That(detected.Current).Contains("'db.restored'");
    await Assert.That(detected.Service).IsEqualTo("billing");
    // The fence's isolation is part of the state reported at start, not a transition of its own.
    await Assert.That(events.Of<OperatingModeChanged>()).IsEmpty();
  }

  [Test]
  public async Task Rebind_EmitsEnvironmentReboundAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(_restored(), new FakeBrokerMarker { Marker = _bound }), sink: events);
    _ = await engine.EnsureResolvedAsync();

    _ = await engine.RebindEnvironmentAsync("promoted after failover", "operator-1");

    var rebound = events.Of<EnvironmentRebound>().Single();
    await Assert.That(rebound.FromBinding).IsEqualTo(_bound);
    await Assert.That(rebound.ToBinding).IsNotEqualTo(_bound);
    await Assert.That(rebound.Actor).IsEqualTo("operator-1");
    await Assert.That(rebound.Reason).IsEqualTo("promoted after failover");
    var changed = events.Of<OperatingModeChanged>().Single();
    await Assert.That(changed.Source).IsEqualTo(OperatingStateSource.Fence);
    await Assert.That(changed.To).IsEqualTo(NORMAL);
    await Assert.That(changed.Reason).Contains("promoted after failover");
  }

  [Test]
  public async Task ARebindByConfiguration_EmitsEnvironmentReboundAsync() {
    var events = new CollectingSink();
    var options = TestOptionsMonitor.Of(NORMAL, "env-a");
    options.CurrentValue.Fence.RebindEnvironment = true;
    var engine = Engines.Build(options, new FakeOperatingStateStore(),
      Engines.Fence(_restored(), new FakeBrokerMarker { Marker = _bound }), sink: events);

    _ = await engine.EnsureResolvedAsync();

    var rebound = events.Of<EnvironmentRebound>().Single();
    await Assert.That(rebound.FromBinding).IsEqualTo(_bound);
    await Assert.That(rebound.Actor).IsEqualTo("configuration");
  }

  [Test]
  public async Task StreamOf_IsOneStreamPerService_WhateverTheCaseAsync() {
    await Assert.That(OperatingModeEventStreams.For("Billing")).IsEqualTo(OperatingModeEventStreams.For("billing"));
    await Assert.That(OperatingModeEventStreams.For("billing")).IsNotEqualTo(OperatingModeEventStreams.For("orders"));
    await Assert.That(() => OperatingModeEventStreams.For(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ARebindBeforeTheStateIsResolved_ReportsNoBindingItCameFromAsync() {
    var events = new CollectingSink();
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(_restored(), new FakeBrokerMarker { Marker = _bound }), sink: events);

    _ = await engine.RebindEnvironmentAsync("promoted", "operator-1");

    await Assert.That(events.Of<EnvironmentRebound>().Single().FromBinding).IsEqualTo(Guid.Empty);
  }
}
