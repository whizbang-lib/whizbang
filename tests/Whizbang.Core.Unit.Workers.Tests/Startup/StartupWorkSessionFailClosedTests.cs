// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// #2915: heavy startup work never runs uncapped because the database refused the ledger's connection. A transient
/// failure of the availability read, the claim or the permit request is asked again after a jittered backoff (at least
/// the refusal floor for a refused connection, and the instance's shared window), until the database answers; only a
/// defect degrades to running directly, as before. Every wait is the test's own delay, recorded and completed at once.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/StartupWorkSession.cs</code-under-test>
[Category("Startup")]
public class StartupWorkSessionFailClosedTests {
  private static readonly Guid _instance = TrackedGuid.New();

  private sealed class Availability : IDatabaseAvailability {
    public bool IsAvailable => true;
    public TimeSpan WaitBeforeAttempt => TimeSpan.Zero;
    public TimeSpan Window { get; init; }
    public int Failures { get; private set; }
    public int Successes { get; private set; }
    public Action<bool>? Handlers { get; private set; }
    public event Action<bool>? AvailabilityChanged { add => Handlers += value; remove => Handlers -= value; }
    public TimeSpan ReportFailure(Exception exception) {
      Failures++;
      return Window;
    }
    public void ReportSuccess() => Successes++;
  }

  private static StartupWorkSession _session(
      FakeStartupWorkLedger ledger, List<TimeSpan> waits, ILogger? logger = null, IDatabaseAvailability? availability = null) =>
    new(ledger, _instance, new StartupWorkOptions { PermitPollInterval = TimeSpan.FromSeconds(1) }, false, null,
      new FakeTimeProvider(), logger) {
      Delay = (wait, _) => {
        waits.Add(wait);
        return Task.CompletedTask;
      },
      Jitter = () => 1d,
      Availability = availability,
    };

  [Test]
  public async Task APermitRequestTheServerRefuses_IsAskedAgainNotSkippedAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("53300", message: "too many clients already"));
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("53300", message: "too many clients already"));
    var waits = new List<TimeSpan>();
    var logger = new FakeLogger<StartupWorkSession>();
    await using var session = _session(ledger, waits, logger);

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(session.HoldsPermit).IsTrue()
      .Because("the work ran only once the permit query answered and granted one");
    await Assert.That(ledger.Calls.Count(c => c == "acquire")).IsEqualTo(3);
    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)])
      .Because("a refused connection waits between the 5 s refusal floor and twice it; the draw is fixed at the top");
    await Assert.That(logger.Collector.GetSnapshot().Count(r => r.Level == LogLevel.Warning && r.Id.Id == 10)).IsEqualTo(2);
  }

  [Test]
  public async Task ALostConnection_GrowsTheWaitFromThePollIntervalAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    var waits = new List<TimeSpan>();
    await using var session = _session(ledger, waits);

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)]);
  }

  [Test]
  public async Task AClaimThatFailsTransiently_IsAskedAgainNotRunWithoutTheRecordAsync() {
    var ledger = new FakeStartupWorkLedger { Claim = StartupWorkClaim.Done };
    ledger.ClaimFailures.Enqueue(FakeDbException.WithSqlState("57P03"));
    var waits = new List<TimeSpan>();
    await using var session = _session(ledger, waits);
    var ran = false;

    var outcome = await session.RunAsync(FrameworkStartupWork.PERSPECTIVE_REGISTRY, "x",
      _ => { ran = true; return Task.FromResult(true); }, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(StartupWorkOutcome.SkippedDone);
    await Assert.That(ran).IsFalse()
      .Because("the record, once it answered, said a peer already did the work");
    await Assert.That(waits).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AnAvailabilityReadThatFailsTransiently_IsAskedAgainNotRunUncappedAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AvailableFailures.Enqueue(FakeDbException.WithSqlState("08001"));
    var waits = new List<TimeSpan>();
    await using var session = _session(ledger, waits);

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(ledger.Calls.Count(c => c == "available")).IsEqualTo(2);
    await Assert.That(session.HoldsPermit).IsTrue();
  }

  [Test]
  public async Task TheSharedWindow_IsWaitedOutAndReportedToAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    var waits = new List<TimeSpan>();
    var availability = new Availability { Window = TimeSpan.FromSeconds(30) };
    await using var session = _session(ledger, waits, availability: availability);

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(30)]);
    await Assert.That(availability.Failures).IsEqualTo(1);
    await Assert.That(availability.Successes).IsGreaterThanOrEqualTo(1);
  }

  [Test]
  public async Task AShorterSharedWindow_LeavesTheOwnWaitAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    var waits = new List<TimeSpan>();
    await using var session = _session(ledger, waits, availability: new Availability { Window = TimeSpan.FromMilliseconds(10) });

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(1)]);
  }

  [Test]
  public async Task AStartCanceledWhileWaiting_EndsWithTheCancellationAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    using var cts = new CancellationTokenSource();
    var session = new StartupWorkSession(ledger, _instance, new StartupWorkOptions(), false, null, new FakeTimeProvider(), null) {
      Delay = (_, _) => {
        cts.Cancel();
        return Task.FromCanceled(cts.Token);
      },
    };

    await Assert.That(async () => await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), cts.Token))
      .Throws<OperationCanceledException>();
    await Assert.That(session.HoldsPermit).IsFalse();
  }

  [Test]
  public async Task APollIntervalLongerThanAMinute_IsItsOwnCeilingAsync() {
    var ledger = new FakeStartupWorkLedger();
    ledger.AcquireFailures.Enqueue(FakeDbException.WithSqlState("08006"));
    var waits = new List<TimeSpan>();
    await using var session = new StartupWorkSession(ledger, _instance,
      new StartupWorkOptions { PermitPollInterval = TimeSpan.FromMinutes(2) }, false, null, new FakeTimeProvider(), null) {
      Delay = (wait, _) => {
        waits.Add(wait);
        return Task.CompletedTask;
      },
      Jitter = () => 1d,
    };

    await session.RunAsync(FrameworkStartupWork.ANALYZE_NEW_INDEXES, "", _ => Task.FromResult(true), CancellationToken.None);

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromMinutes(2)]);
  }
}
