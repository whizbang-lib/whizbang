// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the environment fence's decision table, one row per test, and the rule that a restored copy writes nothing.
/// </summary>
[Category("OperatingMode")]
public class EnvironmentFenceTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly Guid _other = Guid.Parse("22222222-2222-4222-8222-222222222222");

  private static EnvironmentBinding _binding(Guid id, string host = "db.example", string db = "app", string? env = "env-a") =>
    new(id, new EnvironmentIdentity(host, db, "bus.example", env), DateTimeOffset.UnixEpoch, "first");

  [Test]
  public async Task Fence_UnboundDatabase_BindsTheDatabaseAndTheBrokerAsync() {
    var store = new FakeBindingStore();
    var marker = new FakeBrokerMarker();

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Bound);
    await Assert.That(result.BrokerFenced).IsTrue();
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(store.Binding!.BindingId).IsEqualTo(result.Recorded.BindingId);
    await Assert.That(store.Binding.Identity).IsEqualTo(new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"));
    await Assert.That(store.Binding.BoundBy).IsEqualTo("service/instance");
    await Assert.That(marker.Marker).IsEqualTo(result.Recorded.BindingId);
    await Assert.That(result.Isolates).IsFalse();
  }

  [Test]
  public async Task Unbound_AnotherInstanceWonTheRace_IsAMatchOnItsBindingAsync() {
    var store = new FakeBindingStore { RaceWinner = _binding(_bound) };
    var marker = new FakeBrokerMarker { Marker = _bound };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.Recorded.BindingId).IsEqualTo(_bound);
    await Assert.That(result.BrokerFenced).IsTrue();
  }

  [Test]
  public async Task Unbound_ButTheBrokerCarriesAnotherBinding_IsAForeignBrokerAsync() {
    // A fresh database pointed at a broker another environment already owns.
    var store = new FakeBindingStore();
    var marker = new FakeBrokerMarker { Marker = _other };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.ForeignBroker);
    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(result.Isolates).IsTrue();
    await Assert.That(marker.Marker).IsEqualTo(_other);
  }

  [Test]
  public async Task Fence_AllMatch_ProposesNothingAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound) };
    var marker = new FakeBrokerMarker { Marker = _bound };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(result.BrokerFenced).IsTrue();
    await Assert.That(store.Binds).IsEqualTo(0);
  }

  [Test]
  public async Task Fence_BrokerOwnedByAnotherBinding_HoldsMessagingAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound) };
    var marker = new FakeBrokerMarker { Marker = _other };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.ForeignBroker);
    await Assert.That(marker.Marker).IsEqualTo(_other);
  }

  [Test]
  [Arguments("db.other", "app", "env-a")]
  [Arguments("db.example", "app_copy", "env-a")]
  [Arguments("db.example", "app", "env-b")]
  public async Task Fence_DatabaseFromAnotherPlace_IsolatesAsync(string host, string db, string env) {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = host, Database = db };
    var marker = new FakeBrokerMarker { Marker = _other };

    var result = await Engines.Fence(store, marker, env).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(result.Isolates).IsTrue();
    // A restored copy never rebinds the database and never claims a marked broker.
    await Assert.That(store.Binding!.BindingId).IsEqualTo(_bound);
    await Assert.That(store.Rebinds).IsEmpty();
    await Assert.That(marker.Marker).IsEqualTo(_other);
    await Assert.That(result.BrokerFenced).IsFalse();
  }

  [Test]
  public async Task Fence_RestoredCopyOnTheSourcesBroker_HoldsMessagingAsync() {
    // The copy carries the source's binding id, so the source's marker agrees with it: that is exactly the broker the
    // copy must not use. The place decides first.
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var marker = new FakeBrokerMarker { Marker = _bound };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(result.Provisional).IsNull();
    await Assert.That(store.Provisionals).IsEmpty();
    await Assert.That(marker.Checks.Single().Claim).IsFalse();
    await Assert.That(result.ActiveBindingId).IsNull();
  }

  [Test]
  public async Task Fence_RestoredCopyOnAnUnmarkedBroker_RecordsAProvisionalBindingAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var marker = new FakeBrokerMarker();

    var first = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(first.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(first.BrokerFenced).IsTrue();
    await Assert.That(first.Provisional).IsNotNull();
    await Assert.That(first.Provisional!.BindingId).IsNotEqualTo(_bound);
    await Assert.That(marker.Marker).IsEqualTo(first.Provisional.BindingId);
    await Assert.That(first.ActiveBindingId).IsEqualTo(first.Provisional.BindingId);
    // The restored binding is kept, so the copy stays a restored copy until it is rebound.
    await Assert.That(store.Binding!.BindingId).IsEqualTo(_bound);

    // Restarting on its own broker: the marker is the copy's provisional one, still fenced, no second provisional.
    var restart = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);
    await Assert.That(restart.BrokerFenced).IsTrue();
    await Assert.That(restart.Broker).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(restart.Provisional!.BindingId).IsEqualTo(first.Provisional.BindingId);
    await Assert.That(store.Provisionals).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Fence_RestoredCopyWithAProvisionalBinding_OnAnotherBroker_IsNotFencedAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    _ = await Engines.Fence(store, new FakeBrokerMarker()).EvaluateAsync(CancellationToken.None);

    var result = await Engines.Fence(store, new FakeBrokerMarker { Marker = _other }).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task Fence_RestoredCopyOnAnUnmarkedBroker_AnotherInstanceOfTheCopyClaimedItFirst_IsFencedAsync() {
    // Two instances of the copy start together. The first recorded the provisional binding; the second read the broker
    // while it was still unmarked, and by the time it claims, the first has marked it under the same provisional
    // binding: the broker is the copy's own.
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var provisional = new EnvironmentBinding(_other, new EnvironmentIdentity("db.restored", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first");
    store.Provisionals.Add(provisional);
    var marker = new FakeBrokerMarker { MarkedBeforeTheClaim = _other };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(result.BrokerFenced).IsTrue();
    await Assert.That(result.Provisional).IsEqualTo(provisional);
    await Assert.That(store.Provisionals).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Fence_RestoredCopyOnAnUnmarkedBroker_AClaimLostToAnotherBinding_IsNotFencedAsync() {
    // Another binding claims the unmarked broker between the copy's read and its claim: the copy keeps its provisional
    // binding, but the broker is not its own, so messaging stays held.
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var marker = new FakeBrokerMarker { ClaimRaceWinner = _other };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Foreign);
    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(result.Provisional).IsNotNull();
    await Assert.That(marker.Marker).IsEqualTo(_other);
  }

  [Test]
  public async Task Fence_RestoredCopyOnAnotherBindingsBroker_WithNoProvisionalBinding_IsNotFencedAsync() {
    // The broker carries a marker that is neither the source's nor one of the copy's own: another environment's
    // broker. The copy has no provisional binding to compare it with, so it is foreign without a second check.
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var marker = new FakeBrokerMarker { Marker = _other };

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Foreign);
    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(result.Provisional).IsNull();
    await Assert.That(marker.Checks.Single()).IsEqualTo((_bound, false));
    await Assert.That(store.Provisionals).IsEmpty();
  }

  [Test]
  public async Task Fence_RestoredCopyWithoutTheBrokerHalf_IsNotFencedAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound, env: null), Host = "db.restored" };

    var noMarker = await Engines.Fence(store, null, null).EvaluateAsync(CancellationToken.None);
    var noEnvironment = await Engines.Fence(store, new FakeBrokerMarker(), null).EvaluateAsync(CancellationToken.None);

    await Assert.That(noMarker.BrokerFenced).IsFalse();
    await Assert.That(noMarker.Broker).IsNull();
    await Assert.That(noEnvironment.Broker).IsEqualTo(BrokerMarkerCheck.Unverifiable);
    await Assert.That(noEnvironment.BrokerFenced).IsFalse();
    await Assert.That(store.Provisionals).IsEmpty();
  }

  [Test]
  public async Task Fence_RecreatedBroker_RewritesTheMarkerAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound) };
    var marker = new FakeBrokerMarker();

    var result = await Engines.Fence(store, marker).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(marker.Marker).IsEqualTo(_bound);
    await Assert.That(result.BrokerFenced).IsTrue();
  }

  [Test]
  public async Task HostComparison_IgnoresCaseAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "DB.Example" };
    var result = await Engines.Fence(store, new FakeBrokerMarker { Marker = _bound }).EvaluateAsync(CancellationToken.None);
    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
  }

  [Test]
  public async Task ARecordedBindingWithoutAnEnvironmentId_AdoptsTheConfiguredOneAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound, env: null) };
    var marker = new FakeBrokerMarker { Marker = _bound };

    var result = await Engines.Fence(store, marker, "env-a").EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(store.Binding!.Identity.EnvironmentId).IsEqualTo("env-a");
    await Assert.That(store.Rebinds.Single().Reason).Contains("adopted");
  }

  [Test]
  public async Task NoEnvironmentId_TheBrokerHalfDoesNotRun_SoTheBrokerIsNotFencedAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound, env: null) };
    var marker = new FakeBrokerMarker { Marker = _other };

    var result = await Engines.Fence(store, marker, null).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.Broker).IsEqualTo(BrokerMarkerCheck.Unverifiable);
    await Assert.That(result.BrokerFenced).IsFalse();
    await Assert.That(marker.Checks).IsEmpty();
  }

  [Test]
  public async Task AnUnverifiableMarker_LeavesTheBrokerUnfencedAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound) };
    var result = await Engines.Fence(store, new FakeBrokerMarker { Unverifiable = true }).EvaluateAsync(CancellationToken.None);
    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.BrokerFenced).IsFalse();
  }

  [Test]
  public async Task NoBrokerMarker_TheBrokerIsFencedWithTheDatabaseAsync() {
    // An in-process transport never leaves the process: it has no marker to carry.
    var store = new FakeBindingStore { Binding = _binding(_bound) with { Identity = new("db.example", "app", null, "env-a") } };

    var result = await Engines.Fence(store, null).EvaluateAsync(CancellationToken.None);

    await Assert.That(result.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(result.Broker).IsNull();
    await Assert.That(result.BrokerFenced).IsTrue();
    await Assert.That(Engines.Fence(store, null).BrokerNamespace).IsNull();
  }

  [Test]
  public async Task RebindEnvironment_GeneratesANewBindingId_SoALaterRestoreIsStillDetectedAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.other" };
    var marker = new FakeBrokerMarker { Marker = _bound };
    var fence = Engines.Fence(store, marker);

    var binding = await fence.RebindAsync("promotion after failover", "operator-1", CancellationToken.None);

    await Assert.That(binding.BindingId).IsNotEqualTo(_bound);
    await Assert.That(binding.BoundBy).IsEqualTo("operator-1");
    await Assert.That(store.Rebinds.Single().Reason).IsEqualTo("promotion after failover");
    await Assert.That(marker.Writes.Single()).IsEqualTo(binding.BindingId);
    var after = await fence.EvaluateAsync(CancellationToken.None);
    await Assert.That(after.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);

    // A later restore of the rebound database is detected against the new binding.
    store.Host = "db.later-copy";
    var later = await fence.EvaluateAsync(CancellationToken.None);
    await Assert.That(later.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(later.Recorded.BindingId).IsEqualTo(binding.BindingId);
  }

  [Test]
  public async Task Rebind_WithoutAnEnvironmentId_LeavesTheBrokerAloneAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound, env: null) };
    var marker = new FakeBrokerMarker { Marker = _other };

    _ = await Engines.Fence(store, marker, null).RebindAsync("why", "who", CancellationToken.None);

    await Assert.That(marker.Writes).IsEmpty();
    await Assert.That(async () => await Engines.Fence(store, marker).RebindAsync(" ", "who", CancellationToken.None)).Throws<ArgumentException>();
    await Assert.That(async () => await Engines.Fence(store, marker).RebindAsync("why", "", CancellationToken.None)).Throws<ArgumentException>();
  }

  [Test]
  public async Task Constructor_RequiresAStoreAndAnInstanceAsync() {
    await Assert.That(() => new EnvironmentFence(null!, null, () => null, null, "i")).Throws<ArgumentNullException>();
    await Assert.That(() => new EnvironmentFence(new FakeBindingStore(), null, null!, null, "i")).Throws<ArgumentNullException>();
    await Assert.That(() => new EnvironmentFence(new FakeBindingStore(), null, () => null, null, " ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task SameDatabaseAs_RecordedWithoutEnvironment_IgnoresTheCurrentOneAsync() {
    var recorded = new EnvironmentIdentity("h", "d", null, null);
    await Assert.That(recorded.SameDatabaseAs(new EnvironmentIdentity("h", "d", "x", "env"))).IsTrue();
    await Assert.That(() => recorded.SameDatabaseAs(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Fence_OnRestoreDetected_RefuseStart_FailsResolution_AndKeepsMessagingHeldAsync() {
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var options = TestOptionsMonitor.Of(environmentId: "env-a");
    options.CurrentValue.Fence.OnRestoreDetected = RestoreResponse.RefuseStart;
    var engine = Engines.Build(options, fence: Engines.Fence(store, new FakeBrokerMarker()));

    var thrown = await Assert.That(async () => await engine.EnsureResolvedAsync()).Throws<EnvironmentFenceException>();

    await Assert.That(thrown!.Result!.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(thrown.Message).Contains("WHIZ704");
    // The state stays unresolved, so messaging stays held.
    await Assert.That(engine.Current.IsResolved).IsFalse();
    await Assert.That(engine.Can(OperatingCapabilities.MESSAGING_RELAY)).IsFalse();
  }

  [Test]
  public async Task Fence_OnRestoreDetected_RefuseStart_LeavesNoProvisionalBindingAndNoBrokerMarkerAsync() {
    // A service that refuses to start must leave nothing behind: no provisional binding in the restored database and
    // no marker claiming a broker it never ran on.
    var store = new FakeBindingStore { Binding = _binding(_bound), Host = "db.restored" };
    var marker = new FakeBrokerMarker();
    var options = TestOptionsMonitor.Of(environmentId: "env-a");
    options.CurrentValue.Fence.OnRestoreDetected = RestoreResponse.RefuseStart;
    var engine = Engines.Build(options, fence: Engines.Fence(store, marker));

    var thrown = await Assert.That(async () => await engine.EnsureResolvedAsync()).Throws<EnvironmentFenceException>();

    await Assert.That(thrown!.Result!.Verdict).IsEqualTo(EnvironmentFenceVerdict.RestoredCopy);
    await Assert.That(store.Provisionals).IsEmpty();
    await Assert.That(marker.Writes).IsEmpty();
    await Assert.That(marker.Marker).IsNull();
    await Assert.That(marker.Checks.Any(c => c.Claim)).IsFalse();
  }

  [Test]
  public async Task FenceException_HasTheStandardConstructorsAsync() {
    await Assert.That(new EnvironmentFenceException().Message).Contains("refused");
    await Assert.That(new EnvironmentFenceException("m").Message).IsEqualTo("m");
    var inner = new InvalidOperationException("x");
    await Assert.That(new EnvironmentFenceException("m", inner).InnerException).IsSameReferenceAs(inner);
    await Assert.That(new EnvironmentFenceException("m").Result).IsNull();
  }
}
