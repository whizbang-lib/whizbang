// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2910: a role-gated worker's cycle scope. On the instance whose turn it is, with a lane registered, the scope borrows
/// the slot it asks for, binds every registered binder to the slot's connection before anything uses it, and on dispose
/// ends the slot's cycle (heavy for a heavy slot) and returns it. Anywhere else it is a plain scope on the pooled path,
/// and an instance without the turn tells the lane to let its connections go.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceLane.cs</code-under-test>
public class MaintenanceLaneScopeTests {
  [Test]
  public async Task WithNoLaneRegistered_TheScopeIsPlainAsync() {
    await using var provider = _services(lane: null, holder: null).BuildServiceProvider();

    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(scope.OnLane).IsFalse();
    await Assert.That(scope.Slot).IsEqualTo(MaintenanceLaneSlot.Heavy);
    await Assert.That(MaintenanceLaneConnection.IsOnLane(scope.ServiceProvider)).IsFalse();
    await Assert.That(await scope.EndCycleAsync(heavyCycleEnded: true)).IsFalse();
  }

  [Test]
  public async Task AHostWithoutTheConnectionHolder_StillBindsItsBindersAsync() {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var services = new ServiceCollection();
    services.AddSingleton<IMaintenanceLane>(lane);
    services.AddSingleton(holder);
    services.AddSingleton<IMaintenanceLaneBinder>(binder);
    await using var provider = services.BuildServiceProvider();

    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(scope.OnLane).IsTrue();
    await Assert.That(binder.Bound).Count().IsEqualTo(1);
    await Assert.That(MaintenanceLaneConnection.IsOnLane(scope.ServiceProvider)).IsFalse();
  }

  [Test]
  public async Task ALaneThatIsNotAvailable_LeavesTheScopePlainAsync() {
    var lane = new FakeLane { IsAvailable = false };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(scope.OnLane).IsFalse();
    await Assert.That(lane.Acquired).IsEmpty();
  }

  [Test]
  public async Task OnAnInstanceWithoutTheTurn_TheScopeIsPlain_AndTheLaneLetsItsConnectionsGoAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: false);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None)) {
      await Assert.That(scope.OnLane).IsFalse();
    }

    await Assert.That(lane.Acquired).IsEmpty();
    await Assert.That(lane.ReleaseRequests).IsGreaterThanOrEqualTo(1);
  }

  [Test]
  [Arguments(MaintenanceLaneSlot.Heavy, true)]
  [Arguments(MaintenanceLaneSlot.Light, false)]
  public async Task OnTheTurn_TheScopeBorrowsItsSlot_BindsIt_AndOnDisposeEndsTheCycleAndReturnsItAsync(MaintenanceLaneSlot slot, bool heavy) {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, binder).BuildServiceProvider();
    var tracker = new List<string>();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), slot, CancellationToken.None)) {
      scope.ServiceProvider.GetRequiredService<ScopeTracker>().Disposed = () => tracker.Add("scope");
      lane.Leases.Single().Disposed = () => tracker.Add("lease");

      await Assert.That(scope.OnLane).IsTrue();
      await Assert.That(lane.Acquired).IsEquivalentTo([slot]);
      await Assert.That(binder.Bound).Count().IsEqualTo(1);
      await Assert.That(binder.Bound.Single().Services).IsSameReferenceAs(scope.ServiceProvider);
      await Assert.That(binder.Bound.Single().Connection).IsSameReferenceAs(lane.Leases.Single().Connection);
      await Assert.That(MaintenanceLaneConnection.IsOnLane(scope.ServiceProvider)).IsTrue();
      await Assert.That(scope.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection)
        .IsSameReferenceAs(lane.Leases.Single().Connection);
      await Assert.That(lane.Leases.Single().EndedCycles).IsEmpty();
    }

    await Assert.That(lane.Leases.Single().EndedCycles).IsEquivalentTo([heavy])
      .Because("a heavy scope recycles its connection unless its worker ended the cycle itself");
    await Assert.That(tracker).IsEquivalentTo(["scope", "lease"])
      .Because("the scope's contexts are disposed before the slot they ran on goes back");
  }

  [Test]
  public async Task ACycleEndedByTheWorker_IsNotEndedAgainOnDisposeAsync() {
    var lane = new FakeLane { RecycleAnswer = true };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None)) {
      await Assert.That(await scope.EndCycleAsync(heavyCycleEnded: false)).IsTrue();
    }

    await Assert.That(lane.Leases.Single().EndedCycles).IsEquivalentTo([false]);
    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);
  }

  /// <summary>
  /// A unit of a cycle's work that wants a scope of its own (an integrity delivery's handler) gets a child on the same
  /// slot: bound to the parent's connection, borrowing nothing, so it can never wait behind its own parent; disposing it
  /// neither ends the cycle nor returns the slot. A child of a plain scope is plain.
  /// </summary>
  [Test]
  public async Task AChildScope_RunsOnItsParentsSlot_WithoutBorrowingOrReturningOneAsync() {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, binder).BuildServiceProvider();
    var factory = provider.GetRequiredService<IServiceScopeFactory>();

    await using (var parent = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, CancellationToken.None)) {
      await using (var child = parent.CreateChild(factory)) {
        await Assert.That(child.OnLane).IsTrue();
        await Assert.That(child.Slot).IsEqualTo(MaintenanceLaneSlot.Light);
        await Assert.That(child.ServiceProvider).IsNotSameReferenceAs(parent.ServiceProvider);
        await Assert.That(binder.Bound).Count().IsEqualTo(2);
        await Assert.That(binder.Bound[1].Services).IsSameReferenceAs(child.ServiceProvider);
        await Assert.That(binder.Bound[1].Connection).IsSameReferenceAs(lane.Leases.Single().Connection);
        await Assert.That(MaintenanceLaneConnection.IsOnLane(child.ServiceProvider)).IsTrue();
        await Assert.That(await child.EndCycleAsync(heavyCycleEnded: true)).IsFalse();
      }
      await Assert.That(lane.Acquired).Count().IsEqualTo(1);
      await Assert.That(lane.Leases.Single().EndedCycles).IsEmpty();
      await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(0);
    }
    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);

    await using var plainProvider = _services(lane: null, holder: null).BuildServiceProvider();
    var plainFactory = plainProvider.GetRequiredService<IServiceScopeFactory>();
    await using var plain = await MaintenanceLaneScope.CreateAsync(plainFactory, MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await using var plainChild = plain.CreateChild(plainFactory);
    await Assert.That(plainChild.OnLane).IsFalse();
    await Assert.That(() => plain.CreateChild(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AChildWhoseBindFails_DisposesItsScopeAsync() {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, binder).BuildServiceProvider();
    var factory = new CountingScopeFactory(provider);
    await using var parent = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, CancellationToken.None);

    binder.ThrowNext = true;
    await Assert.That(() => parent.CreateChild(factory)).Throws<InvalidOperationException>();

    await Assert.That(factory.DisposedScopes).IsEqualTo(1);
  }

  /// <summary>
  /// #3379: a maintenance step has its scope's provider and not the scope, and opens a scope per stream from it: on the
  /// same slot, borrowing nothing, and from a child as from the parent; off the lane, a plain one.
  /// </summary>
  [Test]
  public async Task AChildOfAStepsProvider_RunsOnTheSameSlot_BorrowingNothing_AndIsPlainOffTheLaneAsync() {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, binder).BuildServiceProvider();

    await using (var parent = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None)) {
      await using (var child = MaintenanceLaneScope.CreateChildOf(parent.ServiceProvider)) {
        await using var grandchild = MaintenanceLaneScope.CreateChildOf(child.ServiceProvider);
        await Assert.That(MaintenanceLaneConnection.IsOnLane(child.ServiceProvider)).IsTrue();
        await Assert.That(binder.Bound.Select(b => b.Services)).IsEquivalentTo([parent.ServiceProvider, child.ServiceProvider, grandchild.ServiceProvider]);
        await Assert.That(binder.Bound.All(b => ReferenceEquals(b.Connection, lane.Leases.Single().Connection))).IsTrue();
      }
      await Assert.That(lane.Acquired).Count().IsEqualTo(1);
      await Assert.That(lane.Leases.Single().EndedCycles).IsEmpty();
      await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(0);
    }

    await using var bare = new ServiceCollection().BuildServiceProvider();
    await using var withoutHolder = MaintenanceLaneScope.CreateChildOf(bare);
    await using var plainProvider = _services(lane: null, holder: null).BuildServiceProvider();
    await using var plain = MaintenanceLaneScope.CreateChildOf(plainProvider);
    await Assert.That(MaintenanceLaneConnection.IsOnLane(plain.ServiceProvider)).IsFalse();
    await Assert.That(MaintenanceLaneConnection.IsOnLane(withoutHolder.ServiceProvider)).IsFalse();
    await Assert.That(() => MaintenanceLaneScope.CreateChildOf(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AChildOfAStepsProvider_WhoseBindingFails_IsDisposedAsync() {
    var lane = new FakeLane();
    var binder = new RecordingBinder();
    var disposed = new List<string>();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var services = _services(lane, holder);
    services.AddSingleton<IMaintenanceLaneBinder>(new ResolvingBinder(binder, disposed));
    services.AddScoped<DisposedWithItsScope>();
    await using var provider = services.BuildServiceProvider();
    await using var parent = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);

    binder.ThrowNext = true;
    await Assert.That(() => MaintenanceLaneScope.CreateChildOf(parent.ServiceProvider)).Throws<InvalidOperationException>();

    await Assert.That(disposed).IsEquivalentTo(["child"]).Because("the scope whose binding failed is handed to nobody, so it is disposed here");
  }

  /// <summary>Resolves a service of the scope it binds, as a driver's binder resolves its context, so a test sees the scope end.</summary>
  private sealed class ResolvingBinder(RecordingBinder inner, List<string> disposed) : IMaintenanceLaneBinder {
    public void Bind(IServiceProvider scopeServices, DbConnection connection) {
      scopeServices.GetRequiredService<DisposedWithItsScope>().Disposed = () => disposed.Add("child");
      inner.Bind(scopeServices, connection);
    }
  }

  private sealed class DisposedWithItsScope : IDisposable {
    public Action? Disposed { get; set; }

    public void Dispose() => Disposed?.Invoke();
  }

  [Test]
  public async Task ABindThatFails_ReturnsTheSlot_AndDisposesTheScopeAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, new RecordingBinder { Throw = true }).BuildServiceProvider();
    var factory = new CountingScopeFactory(provider);

    await Assert.That(async () => await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, CancellationToken.None))
      .Throws<InvalidOperationException>();

    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);
    await Assert.That(factory.DisposedScopes).IsEqualTo(1);
  }

  [Test]
  public async Task AnOpenThatFails_ReturnsTheSlotAsync() {
    var lane = new FakeLane { OpenThrows = true };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    await Assert.That(async () => await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Light, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);
  }

  [Test]
  public async Task AWaitThatTimesOut_DisposesTheScope_AndPropagatesAsync() {
    var lane = new FakeLane { AcquireThrows = true };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();
    var factory = new CountingScopeFactory(provider);

    await Assert.That(async () => await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, CancellationToken.None))
      .Throws<TimeoutException>();

    await Assert.That(factory.DisposedScopes).IsEqualTo(1);
  }

  [Test]
  public async Task ANullFactory_IsRefusedAsync() {
    await Assert.That(async () => await MaintenanceLaneScope.CreateAsync(null!, MaintenanceLaneSlot.Heavy, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => MaintenanceLaneConnection.IsOnLane(null!)).Throws<ArgumentNullException>();
    await using var bare = new ServiceCollection().BuildServiceProvider();
    await Assert.That(MaintenanceLaneConnection.IsOnLane(bare)).IsFalse();
  }

  [Test]
  public async Task MaintainerDuty_TellsARegisteredLaneToLetGo_OnlyWhenTheAnswerIsNoAsync() {
    var lane = new FakeLane();
    await using (var notHeld = new ServiceCollection().AddSingleton<IMaintenanceLane>(lane)
        .AddSingleton(await MaintainerDutyHolders.ElectedAsync(grants: false)).BuildServiceProvider()) {
      await Assert.That(MaintainerDuty.IsThisInstancesTurn(notHeld)).IsFalse();
    }
    await Assert.That(lane.ReleaseRequests).IsEqualTo(1);

    await using (var held = new ServiceCollection().AddSingleton<IMaintenanceLane>(lane)
        .AddSingleton(await MaintainerDutyHolders.ElectedAsync(grants: true)).BuildServiceProvider()) {
      await Assert.That(MaintainerDuty.IsThisInstancesTurn(held)).IsTrue();
    }
    await Assert.That(lane.ReleaseRequests).IsEqualTo(1);
  }

  /// <summary>
  /// The slot's connection is ambient for the rest of the flow that opened a lane scope, so a singleton that cannot see
  /// the scope (the heavy-work admission, a step built on a singleton store) still finds the lane; once the scope is
  /// disposed it is gone, and a flow that never opened one has none.
  /// </summary>
  [Test]
  public async Task InALaneScope_TheSlotsConnectionIsAmbientToTheFlow_UntilTheScopeIsDisposedAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();
    var before = MaintenanceLaneConnection.Current;

    var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var inScope = MaintenanceLaneConnection.Current;
    var inACallee = await _ambientInACalleeAsync();
    await scope.DisposeAsync();

    await Assert.That(before).IsNull();
    await Assert.That(inScope).IsSameReferenceAs(lane.Leases.Single().Connection);
    await Assert.That(inACallee).IsSameReferenceAs(lane.Leases.Single().Connection).Because("the ambient flows into what the scope's flow calls");
    await Assert.That(MaintenanceLaneConnection.Current).IsNull().Because("a disposed scope's slot may be recycled, so it is no longer ambient");
  }

  /// <summary>
  /// A plain scope (no lane registered, or no turn) inside a lane scope's flow leaves the outer slot ambient; a nested
  /// lane scope is ambient while it lives and gives the outer slot back when it is disposed, in either order.
  /// </summary>
  [Test]
  public async Task NestedScopes_TheInnermostLaneIsAmbient_AndDisposingItGivesTheOuterBackInEitherOrderAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();
    var factory = provider.GetRequiredService<IServiceScopeFactory>();
    await using var plainProvider = _services(lane: null, holder: null).BuildServiceProvider();

    var outer = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var plain = await MaintenanceLaneScope.CreateAsync(plainProvider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var underPlain = MaintenanceLaneConnection.Current;
    await plain.DisposeAsync();
    var inner = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, CancellationToken.None);
    var underInner = MaintenanceLaneConnection.Current;
    await inner.DisposeAsync();
    var afterInner = MaintenanceLaneConnection.Current;

    var second = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, CancellationToken.None);
    await outer.DisposeAsync();
    var afterOuterFirst = MaintenanceLaneConnection.Current;
    await second.DisposeAsync();

    await Assert.That(underPlain).IsSameReferenceAs(lane.Leases[0].Connection);
    await Assert.That(underInner).IsSameReferenceAs(lane.Leases[1].Connection);
    await Assert.That(afterInner).IsSameReferenceAs(lane.Leases[0].Connection);
    await Assert.That(afterOuterFirst).IsSameReferenceAs(lane.Leases[2].Connection)
      .Because("disposing an outer scope first leaves the live inner one ambient");
    await Assert.That(MaintenanceLaneConnection.Current).IsNull();
  }

  [Test]
  public async Task AScopeThatFailsToOpen_LeavesNoAmbientConnectionAsync() {
    var lane = new FakeLane { OpenThrows = true };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    // Called in the test's own flow, not in a lambda, so whatever the call leaves ambient is visible here.
    Exception? thrown = null;
    try {
      _ = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    } catch (NpgsqlException ex) {
      thrown = ex;
    }

    await Assert.That(thrown).IsNotNull();
    await Assert.That(lane.Leases.Single().Connection).IsNotNull();
    await Assert.That(MaintenanceLaneConnection.Current).IsNull();
  }

  // ===== #2939: a host whose contexts reach more than one database =====

  /// <summary>
  /// #2939: a binder whose data access is on another database is bound to a slot of that database's lane, borrowed for
  /// the same cycle and the same kind of slot, never to the host lane's connection; the host lane's connection stays the
  /// ambient one. Disposing the scope ends and returns both slots; a child binds to both without borrowing again.
  /// </summary>
  [Test]
  [Arguments(MaintenanceLaneSlot.Heavy, true)]
  [Arguments(MaintenanceLaneSlot.Light, false)]
  public async Task ABinderOnAnotherDatabase_IsBoundToItsOwnLanesSlot_BorrowedForTheSameCycleAsync(MaintenanceLaneSlot slot, bool heavy) {
    var lane = new FakeLane();
    var other = new FakeLane();
    var host = new RecordingBinder();
    var elsewhere = new RecordingBinder { Lane = _ => other };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var services = _services(lane, holder, host);
    services.AddSingleton<IMaintenanceLaneBinder>(elsewhere);
    await using var provider = services.BuildServiceProvider();
    var factory = provider.GetRequiredService<IServiceScopeFactory>();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(factory, slot, CancellationToken.None)) {
      await Assert.That(lane.Acquired).IsEquivalentTo([slot]);
      await Assert.That(other.Acquired).IsEquivalentTo([slot]).Because("the other database's lane lends the same kind of slot");
      await Assert.That(host.Bound.Single().Connection).IsSameReferenceAs(lane.Leases.Single().Connection);
      await Assert.That(elsewhere.Bound.Single().Connection).IsSameReferenceAs(other.Leases.Single().Connection)
        .Because("a context is never bound to a lane on another database");
      await Assert.That(MaintenanceLaneConnection.Current).IsSameReferenceAs(lane.Leases.Single().Connection);
      await Assert.That(scope.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection)
        .IsSameReferenceAs(lane.Leases.Single().Connection);
      await using (var child = scope.CreateChild(factory)) {
        await Assert.That(elsewhere.Bound[1].Connection).IsSameReferenceAs(other.Leases.Single().Connection);
        await Assert.That(host.Bound[1].Connection).IsSameReferenceAs(lane.Leases.Single().Connection);
      }
      await Assert.That(other.Acquired).Count().IsEqualTo(1).Because("a child borrows nothing");
    }

    await Assert.That(lane.Leases.Single().EndedCycles).IsEquivalentTo([heavy]);
    await Assert.That(other.Leases.Single().EndedCycles).IsEquivalentTo([heavy])
      .Because("the other database's slot recycles after heavy work too");
    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);
    await Assert.That(other.Leases.Single().DisposeCount).IsEqualTo(1);
  }

  [Test]
  public async Task TwoBindersOnTheSameOtherDatabase_ShareOneSlotAsync() {
    var lane = new FakeLane();
    var other = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var first = new RecordingBinder { Lane = _ => other };
    var second = new RecordingBinder { Lane = _ => other };
    var services = _services(lane, holder, first);
    services.AddSingleton<IMaintenanceLaneBinder>(second);
    await using var provider = services.BuildServiceProvider();

    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(other.Acquired).Count().IsEqualTo(1);
    await Assert.That(second.Bound.Single().Connection).IsSameReferenceAs(first.Bound.Single().Connection);
  }

  [Test]
  public async Task ABinderWhoseDatabaseHasNoLane_StaysOnThePooledPathAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    var unbound = new RecordingBinder { Lane = _ => null };
    var host = new RecordingBinder();
    var services = _services(lane, holder, unbound);
    services.AddSingleton<IMaintenanceLaneBinder>(host);
    await using var provider = services.BuildServiceProvider();
    var factory = provider.GetRequiredService<IServiceScopeFactory>();

    await using var scope = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await using var child = scope.CreateChild(factory);

    await Assert.That(scope.OnLane).IsTrue();
    await Assert.That(unbound.Bound).IsEmpty().Because("a context whose database has no lane is left on the pooled path");
    await Assert.That(host.Bound).Count().IsEqualTo(2);
    await Assert.That(lane.Acquired).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AnotherDatabasesSlotThatFailsToOpen_ReturnsEverySlot_AndDisposesTheScopeAsync() {
    var lane = new FakeLane();
    var other = new FakeLane { OpenThrows = true };
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, new RecordingBinder { Lane = _ => other }).BuildServiceProvider();
    var factory = new CountingScopeFactory(provider);

    await Assert.That(async () => await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(lane.Leases.Single().DisposeCount).IsEqualTo(1);
    await Assert.That(other.Leases.Single().DisposeCount).IsEqualTo(1);
    await Assert.That(factory.DisposedScopes).IsEqualTo(1);
    await Assert.That(MaintenanceLaneConnection.Current).IsNull();
  }

  [Test]
  public async Task ACycleEndedByTheWorker_EndsEveryDatabasesSlotOnceAsync() {
    var lane = new FakeLane { RecycleAnswer = true };
    var other = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder, new RecordingBinder { Lane = _ => other }).BuildServiceProvider();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None)) {
      await Assert.That(await scope.EndCycleAsync(heavyCycleEnded: false)).IsTrue()
        .Because("the answer is the host lane's slot's");
    }

    await Assert.That(lane.Leases.Single().EndedCycles).IsEquivalentTo([false]);
    await Assert.That(other.Leases.Single().EndedCycles).IsEquivalentTo([false]);
  }

  [Test]
  public async Task ABinderThatSaysNothing_IsOnTheHostLaneAsync() {
    IMaintenanceLaneBinder binder = new DefaultBinder();
    var lane = new FakeLane();

    await Assert.That(binder.LaneOf(lane)).IsSameReferenceAs(lane);
  }

  private sealed class DefaultBinder : IMaintenanceLaneBinder {
    public void Bind(IServiceProvider scopeServices, DbConnection connection) {
      // Never bound in this test.
    }
  }

  private static async Task<DbConnection?> _ambientInACalleeAsync() {
    await Task.Yield();
    return MaintenanceLaneConnection.Current;
  }

  [Test]
  public async Task ABorrowerName_IsForwardedToTheLaneAsync() {
    var lane = new FakeLane();
    var holder = await MaintainerDutyHolders.ElectedAsync(grants: true);
    await using var provider = _services(lane, holder).BuildServiceProvider();

    await using var scope = await MaintenanceLaneScope.CreateAsync(
      provider.GetRequiredService<IServiceScopeFactory>(),
      MaintenanceLaneSlot.Heavy,
      "OriginReattributionWorker",
      CancellationToken.None);

    await Assert.That(lane.Borrowers).Count().IsEqualTo(1);
    await Assert.That(lane.Borrowers[0]).IsEqualTo("OriginReattributionWorker");
  }

  // ===== Helpers =====

  private static ServiceCollection _services(FakeLane? lane, DutyHolderWorker? holder, IMaintenanceLaneBinder? binder = null) {
    var services = new ServiceCollection();
    services.AddScoped<ScopeTracker>();
    services.AddScoped<MaintenanceLaneConnection>();
    if (lane is not null) {
      services.AddSingleton<IMaintenanceLane>(lane);
    }
    if (holder is not null) {
      services.AddSingleton(holder);
    }
    if (binder is not null) {
      services.AddSingleton(binder);
    }
    return services;
  }

  /// <summary>The host's scope factory, counting the scopes it hands out that are disposed.</summary>
  private sealed class CountingScopeFactory(IServiceProvider provider) : IServiceScopeFactory {
    private readonly IServiceScopeFactory _inner = provider.GetRequiredService<IServiceScopeFactory>();

    public int DisposedScopes { get; private set; }

    public IServiceScope CreateScope() => new Counted(_inner.CreateScope(), this);

    private sealed class Counted(IServiceScope inner, CountingScopeFactory owner) : IServiceScope, IAsyncDisposable {
      public IServiceProvider ServiceProvider => inner.ServiceProvider;

      public void Dispose() {
        owner.DisposedScopes++;
        inner.Dispose();
      }

      public ValueTask DisposeAsync() {
        owner.DisposedScopes++;
        return ((IAsyncDisposable)inner).DisposeAsync();
      }
    }
  }

  private sealed class ScopeTracker : IAsyncDisposable {
    public Action? Disposed { get; set; }

    public ValueTask DisposeAsync() {
      Disposed?.Invoke();
      return ValueTask.CompletedTask;
    }
  }

  private sealed class RecordingBinder : IMaintenanceLaneBinder {
    public List<(IServiceProvider Services, DbConnection Connection)> Bound { get; } = [];
    public bool Throw { get; init; }
    public bool ThrowNext { get; set; }
    public Func<IMaintenanceLane, IMaintenanceLane?>? Lane { get; init; }

    public IMaintenanceLane? LaneOf(IMaintenanceLane hostLane) => Lane is null ? hostLane : Lane(hostLane);

    public void Bind(IServiceProvider scopeServices, DbConnection connection) {
      if (Throw || ThrowNext) {
        throw new InvalidOperationException("bind failed");
      }
      Bound.Add((scopeServices, connection));
    }
  }

  private sealed class FakeLane : IMaintenanceLane {
    public bool IsAvailable { get; init; } = true;
    public List<MaintenanceLaneSlot> Acquired { get; } = [];
    public List<string?> Borrowers { get; } = [];
    public List<FakeLease> Leases { get; } = [];
    public int ReleaseRequests { get; private set; }
    public bool AcquireThrows { get; init; }
    public bool OpenThrows { get; init; }
    public bool RecycleAnswer { get; init; }

    public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
      AcquireAsync(slot, borrower: null, cancellationToken);

    public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, string? borrower, CancellationToken cancellationToken) {
      _ = cancellationToken;
      if (AcquireThrows) {
        throw new TimeoutException("no slot");
      }
      Acquired.Add(slot);
      Borrowers.Add(borrower);
      var lease = new FakeLease(OpenThrows, RecycleAnswer);
      Leases.Add(lease);
      return ValueTask.FromResult<IMaintenanceLaneLease>(lease);
    }

    public void ReleaseOnRoleLoss() => ReleaseRequests++;
  }

  private sealed class FakeLease(bool openThrows, bool recycleAnswer) : IMaintenanceLaneLease {
    public NpgsqlConnection Connection { get; } = new();
    public List<bool> EndedCycles { get; } = [];
    public int DisposeCount { get; private set; }
    public Action? Disposed { get; set; }

    public ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
      openThrows ? throw new NpgsqlException("refused") : ValueTask.FromResult<DbConnection>(Connection);

    public ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) {
      EndedCycles.Add(heavyCycleEnded);
      return ValueTask.FromResult(recycleAnswer);
    }

    public ValueTask DisposeAsync() {
      DisposeCount++;
      Disposed?.Invoke();
      return ValueTask.CompletedTask;
    }
  }
}
