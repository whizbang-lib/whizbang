// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

// Each AcquireAsync is awaited once and each lease returned once; the rule reads a lease returned before its scope ends
// as a second consumption of the ValueTask that produced it.
#pragma warning disable S5034

/// <summary>
/// #2910: how the maintenance lane hands out its slots. Slot 1 is reserved for the light loops, so a heavy step never
/// holds it and a light loop never queues behind one; the heavy work shares slots 2 to N; a light loop may borrow a free
/// heavy slot. A wait is first come, first served among the waiters a returned slot can serve, cancellable, logged once
/// when long, and bounded. Nothing here opens a connection: a slot opens only when its lease is opened.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/MaintenanceLane.cs</code-under-test>
[Category("Shard1")]
public class MaintenanceLaneTests {
  // Never opened: the allocation tests borrow and return slots without touching a server.
  private const string UNOPENED = "Host=127.0.0.1;Port=1;Username=lane;Password=lane;Database=lane";
  private static readonly Guid _instance = Guid.Parse("0193d4a4-0000-7000-8000-0000000000aa");

  [Test]
  public async Task AHeavyStep_TakesAHeavySlot_AndALightLoop_TakesTheReservedSlotAsync() {
    await using var lane = _lane(size: 3);

    await using var heavy1 = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await using var heavy2 = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await using var light = await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None);

    await Assert.That(_slot(heavy1)).IsEqualTo(2);
    await Assert.That(_slot(heavy2)).IsEqualTo(3);
    await Assert.That(_slot(light)).IsEqualTo(MaintenanceLane.LIGHT_SLOT);
    await Assert.That(lane.Size).IsEqualTo(3);
  }

  [Test]
  public async Task WithEveryHeavySlotHeld_AndAHeavyStepWaiting_ALightLoopIsServedAtOnceAsync() {
    await using var lane = _lane(size: 2);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var waitingHeavy = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    var light = lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None).AsTask();

    await Assert.That(light.IsCompletedSuccessfully).IsTrue()
      .Because("the light slot is reserved: a heavy step holding the heavy slot cannot delay a checkpoint publish");
    await Assert.That(waitingHeavy.IsCompleted).IsFalse();
    await using (var lease = await light) {
      await Assert.That(_slot(lease)).IsEqualTo(MaintenanceLane.LIGHT_SLOT);
    }
    await Assert.That(waitingHeavy.IsCompleted).IsFalse()
      .Because("a heavy step never takes the light slot, even a free one");

    await heavy.DisposeAsync();
    await using var served = await waitingHeavy;
    await Assert.That(_slot(served)).IsEqualTo(2);
  }

  [Test]
  public async Task ALightLoop_BorrowsAFreeHeavySlot_WhenItsOwnIsBusyAsync() {
    await using var lane = _lane(size: 2);
    await using var light1 = await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None);

    await using var light2 = await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None);

    await Assert.That(_slot(light2)).IsEqualTo(2);
  }

  [Test]
  public async Task WithOneSlot_LightAndHeavyShareItAsync() {
    await using var lane = _lane(size: 1);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var light = lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None).AsTask();

    await Assert.That(_slot(heavy)).IsEqualTo(1);
    await Assert.That(light.IsCompleted).IsFalse();
    await heavy.DisposeAsync();
    await using var served = await light;
    await Assert.That(_slot(served)).IsEqualTo(1);
  }

  [Test]
  public async Task AReturnedSlot_GoesToTheFirstWaiterItCanServeAsync() {
    await using var lane = _lane(size: 2);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var light = await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None);
    var firstHeavy = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();
    var secondLight = lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None).AsTask();

    // The light slot comes back first: the heavy waiter ahead cannot use it, so the light waiter behind it gets it.
    await light.DisposeAsync();
    await using (var servedLight = await secondLight) {
      await Assert.That(_slot(servedLight)).IsEqualTo(MaintenanceLane.LIGHT_SLOT);
    }
    await Assert.That(firstHeavy.IsCompleted).IsFalse();

    await heavy.DisposeAsync();
    await using var servedHeavy = await firstHeavy;
    await Assert.That(_slot(servedHeavy)).IsEqualTo(2);
  }

  [Test]
  public async Task ACanceledWait_LeavesTheQueue_AndTheSlotGoesToTheNextAsync() {
    await using var lane = _lane(size: 2);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    using var cancel = new CancellationTokenSource();
    var canceled = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, cancel.Token).AsTask();
    var next = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    await cancel.CancelAsync();
    await Assert.That(async () => await canceled).Throws<OperationCanceledException>();
    await heavy.DisposeAsync();

    await using var served = await next;
    await Assert.That(_slot(served)).IsEqualTo(2);
  }

  [Test]
  public async Task AWaitAlreadyCanceled_TakesNoSlotAsync() {
    await using var lane = _lane(size: 2);

    await Assert.That(async () => await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, new CancellationToken(canceled: true)))
      .Throws<OperationCanceledException>();
    await using var lease = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(_slot(lease)).IsEqualTo(2);
  }

  [Test]
  public async Task ALongWait_IsLoggedOnce_AndAWaitPastTheBound_FailsNamingTheLaneAsync() {
    var clock = new FakeTimeProvider();
    var logger = new ListLogger();
    await using var lane = _lane(size: 2, clock, logger);
    await using var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var waiting = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    clock.Advance(MaintenanceLane.LongWait);
    await logger.FirstWarning.Task;
    clock.Advance(MaintenanceLane.MaxWait - MaintenanceLane.LongWait);

    var failure = await Assert.That(async () => await waiting).Throws<TimeoutException>();
    await Assert.That(failure!.Message).Contains("Heavy").And.Contains("Whizbang:ConnectionLanes:MaintenanceSize");
    await Assert.That(logger.Warnings).Count().IsEqualTo(1);
    await Assert.That(logger.Warnings.Single()).Contains("Heavy");

    // The timed-out waiter left the queue: the returned slot is free for the next borrower.
    await heavy.DisposeAsync();
    await using var next = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(_slot(next)).IsEqualTo(2);
  }

  [Test]
  public async Task AWaitServedAfterItWasLogged_SucceedsAsync() {
    var clock = new FakeTimeProvider();
    var logger = new ListLogger();
    await using var lane = _lane(size: 2, clock, logger);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var waiting = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    clock.Advance(MaintenanceLane.LongWait);
    await logger.FirstWarning.Task;
    await heavy.DisposeAsync();

    await using var served = await waiting;
    await Assert.That(_slot(served)).IsEqualTo(2);
  }

  [Test]
  public async Task ALease_ReturnsItsSlotOnce_AndEndsItsCycleThroughTheSlotAsync() {
    await using var lane = _lane(size: 2);
    var lease = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(await lease.EndCycleAsync(heavyCycleEnded: true)).IsFalse()
      .Because("nothing was opened, so there is nothing to close");
    await lease.DisposeAsync();
    await lease.DisposeAsync();
    // An idle slot holding no connection has nothing to let go.
    lane.ReleaseOnRoleLoss();
    var again = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var waiting = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    await Assert.That(waiting.IsCompleted).IsFalse()
      .Because("a second dispose of the first lease did not return the slot a second time");
    await again.DisposeAsync();
    await (await waiting).DisposeAsync();
  }

  [Test]
  public async Task ADisposedLane_RefusesABorrow_AndFailsItsWaitersAsync() {
    var lane = _lane(size: 2);
    var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);
    var waiting = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None).AsTask();

    await lane.DisposeAsync();
    await lane.DisposeAsync();
    lane.ReleaseOnRoleLoss();

    await Assert.That(async () => await waiting).Throws<ObjectDisposedException>();
    await Assert.That(async () => await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None)).Throws<ObjectDisposedException>();
    await heavy.DisposeAsync();
  }

  [Test]
  public async Task Create_NamesEachSlotUnderTheLanePrefix_AndRefusesWhatItCannotBuildAsync() {
    var options = new ConnectionLaneOptions { MaintenanceSize = 3 };
    await using var lane = MaintenanceLane.Create(UNOPENED, _instance, options, new ListLogger(), new FakeTimeProvider());
    await using var light = await lane.AcquireAsync(MaintenanceLaneSlot.Light, CancellationToken.None);
    await using var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None);

    await Assert.That(lane.Size).IsEqualTo(3);
    await Assert.That(MaintenanceLane.ApplicationNameOf(light)).IsEqualTo(ConnectionLaneNames.MaintenanceSlot(_instance, 1));
    await Assert.That(MaintenanceLane.ApplicationNameOf(heavy)).IsEqualTo(ConnectionLaneNames.MaintenanceSlot(_instance, 2));
    await Assert.That(() => MaintenanceLane.Create(" ", _instance, options, new ListLogger(), new FakeTimeProvider())).Throws<ArgumentException>();
    await Assert.That(() => MaintenanceLane.Create(UNOPENED, _instance, null!, new ListLogger(), new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => MaintenanceLane.Create(UNOPENED, _instance, options, null!, new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => MaintenanceLane.Create(UNOPENED, _instance, options, new ListLogger(), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => MaintenanceLane.ApplicationNameOf(null!)).Throws<ArgumentException>();
  }

  [Test]
  public async Task TheUnavailableLane_LendsNothing_AndHasNothingToReleaseAsync() {
    var lane = UnavailableMaintenanceLane.Instance;
    lane.ReleaseOnRoleLoss();

    await Assert.That(lane.IsAvailable).IsFalse();
    await Assert.That(async () => await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, CancellationToken.None)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task ALongWait_WithBorrowersNamed_LogsBothWaitingAndHoldingBorrowersAsync() {
    var clock = new FakeTimeProvider();
    var logger = new ListLogger();
    await using var lane = _lane(size: 2, clock, logger);
    await using var heavy = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, "IntegrityAuditWorker.Audit", CancellationToken.None);
    var waiting = lane.AcquireAsync(MaintenanceLaneSlot.Heavy, "MaintenanceWorker", CancellationToken.None).AsTask();

    clock.Advance(MaintenanceLane.LongWait);
    await logger.FirstWarning.Task;

    var warning = logger.Warnings.Single();
    await Assert.That(warning).Contains("Heavy")
      .And.Contains("MaintenanceWorker")
      .And.Contains("IntegrityAuditWorker.Audit");

    await heavy.DisposeAsync();
    await using var served = await waiting;
  }

  // ===== Helpers =====

  private static MaintenanceLane _lane(int size, TimeProvider? clock = null, ILogger? logger = null) =>
    MaintenanceLane.Create(UNOPENED, _instance, new ConnectionLaneOptions { MaintenanceSize = size }, logger ?? new ListLogger(),
      clock ?? new FakeTimeProvider());

  private static int _slot(IMaintenanceLaneLease lease) => MaintenanceLane.SlotNumberOf(lease);

  private sealed class ListLogger : ILogger {
    public List<string> Warnings { get; } = [];
    public TaskCompletionSource FirstWarning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel != LogLevel.Warning) {
        return;
      }
      lock (Warnings) {
        Warnings.Add(formatter(state, exception));
      }
      FirstWarning.TrySetResult();
    }
  }
}
