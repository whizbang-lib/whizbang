// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// How long the claim loop waits between claims when nothing wakes it (#3495): one second after an empty claim and after
/// one that only offered the same work again, for as long as that lasts, so work whose doorbell was lost is claimed in
/// about a second. Failures back off on a count of their own.
/// </summary>
/// <remarks>
/// The clock is fake, and moves only to the end of a pause the loop has armed a timer for, so the time between two claims
/// is exactly what the loop chose.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#one-second-between-claims</docs>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
public class ClaimWorkerCalmCadenceTests {
  private const int SECOND = 1_000;

  [Test]
  public async Task Calm_ItClaimsEverySecond_AndNeverSlowsDownAsync() {
    await using var host = new Host();

    var gaps = await host.GapsAsync(claims: 120);

    await Assert.That(gaps.Distinct()).IsEquivalentTo([SECOND])
      .Because("an idle service is where a lost doorbell waits longest, so an idle backoff is the one thing this must not have");
  }

  [Test]
  public async Task OfferingTheSameWorkAgain_ItClaimsEverySecondAsync() {
    await using var host = new Host { Script = { Claim = _ => Outcome.SameWork } };

    var gaps = await host.GapsAsync(claims: 40);

    await Assert.That(gaps.Skip(1).Distinct()).IsEquivalentTo([SECOND])
      .Because("new work can lose its doorbell while this instance is still busy with what it holds");
  }

  /// <summary>Completions wake the loop constantly. They must not set its pace (#635), nor stretch it.</summary>
  [Test]
  [Arguments(Outcome.Nothing)]
  [Arguments(Outcome.SameWork)]
  public async Task UnderConstantCompletions_ItStillClaimsOnceASecondAsync(Outcome outcome) {
    await using var host = new Host { Script = { Claim = _ => outcome } };
    host.Script.AfterClaim = () => {
      if (host.Script.HasMade(2)) { // the first find is fresh work, which its completions may follow up at once
        host.Worker.RequestImmediatePoll();
      }
    };

    var gaps = await host.GapsAsync(claims: 40);

    await Assert.That(gaps.Skip(1).Distinct()).IsEquivalentTo([SECOND]);
  }

  /// <summary>A host with no notification driver has no doorbells at all, and gets the same second from the same loop.</summary>
  [Test]
  public async Task WithoutANotificationDriver_ItClaimsEverySecondAsync() {
    await using var host = new Host(gate: NullNotifySignalingGate.Instance);

    var gaps = await host.GapsAsync(claims: 40);

    await Assert.That(gaps.Distinct()).IsEquivalentTo([SECOND]);
  }

  [Test]
  public async Task WhileNotifyIsDown_ItClaimsAtLeastEverySecondAsync() {
    await using var host = new Host(gate: new Gate(available: false));

    var gaps = await host.GapsAsync(claims: 40);

    await Assert.That(gaps.Distinct()).IsEquivalentTo([SECOND]);
  }

  /// <summary>
  /// Inside the linger the loop pauses half a second at a time, as before: once after the find, then a nap and a wait
  /// after each empty claim, because the two together are its worst case.
  /// </summary>
  [Test]
  public async Task AfterFreshWork_TheLingerPollsAsBefore_ThenItIsEverySecondAsync() {
    await using var host = new Host { Script = { Claim = call => call == 1 ? Outcome.NewWork : Outcome.Nothing } };

    _ = await host.GapsAsync(claims: 20);

    var lingering = host.Pauses.TakeWhile(static p => p == 500).ToList();
    await Assert.That(lingering.Sum()).IsBetween(8_000, 9_000).Because("the linger is 8 seconds, unchanged");
    await Assert.That(host.Pauses[lingering.Count..].Distinct()).IsEquivalentTo([SECOND]);
  }

  [Test]
  public async Task TheInterval_IsTheConfiguredOneAsync() {
    await using var host = new Host(new ClaimWorkerOptions { NotifyHealthyPollingIntervalMilliseconds = 3_000 });

    await Assert.That((await host.GapsAsync(claims: 10)).Distinct()).IsEquivalentTo([3_000]);
  }

  [Test]
  public async Task TheLongestPauseAllowed_CapsItAsync() {
    await using var host = new Host(new ClaimWorkerOptions { PollingMaxIntervalMilliseconds = 400 });

    await Assert.That((await host.GapsAsync(claims: 10)).Distinct()).IsEquivalentTo([400]);
  }

  /// <summary>The setting's documented meaning: no safety net while NOTIFY is healthy. It gives up the one-second guarantee.</summary>
  [Test]
  public async Task WithTheSafetyNetOff_AHealthyHostWaitsAsBefore_AndOneWithoutNotifyDoesNotAsync() {
    await using var healthy = new Host(new ClaimWorkerOptions { EnableSafetyNetPoll = false });
    await using var down = new Host(new ClaimWorkerOptions { EnableSafetyNetPoll = false }, new Gate(available: false));

    await Assert.That((await healthy.GapsAsync(claims: 5)).Distinct()).IsEquivalentTo([20_000]);
    await Assert.That((await down.GapsAsync(claims: 5)).Distinct()).IsEquivalentTo([SECOND]);
  }

  // ---- failures --------------------------------------------------------------------------------------

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AFailingDatabase_IsTriedLessAndLess_AndTheFirstAnswerRestoresTheSecondAsync(bool notifyHealthy) {
    await using var host = new Host(gate: new Gate(notifyHealthy)) {
      Script = { Claim = call => call is > 30 and <= 36 ? Outcome.Failure : Outcome.Nothing },
    };

    var gaps = await host.GapsAsync(claims: 42);

    await Assert.That(gaps[..30].Distinct()).IsEquivalentTo([SECOND]);
    await Assert.That(gaps[30..36]).IsEquivalentTo([1_000, 2_000, 4_000, 8_000, 10_000, 10_000])
      .Because("a run of failures doubles the wait to its cap, whatever the thirty empty claims before it");
    await Assert.That(gaps[36..].Distinct()).IsEquivalentTo([SECOND]);
  }

  [Test]
  public async Task AFailedClaim_KeepsItsDoorbell_ButDoesNotRetryAtOnceAsync() {
    await using var host = new Host { Script = { Claim = call => call == 1 ? Outcome.Failure : Outcome.Nothing } };
    host.Worker.SignalNewWork();

    var gaps = await host.GapsAsync(claims: 2);

    await Assert.That(gaps[0]).IsEqualTo(SECOND).Because("a doorbell that could not be answered must not turn a failing database into a busy loop");
  }

  [Test]
  public async Task ADoorbell_CutsAFailuresWaitShortAsync() {
    await using var host = new Host { Script = { Claim = call => call <= 5 ? Outcome.Failure : Outcome.Nothing } };
    await host.StartAsync();
    for (var i = 0; i < 4; i++) {
      host.EndPause(await host.NextPauseAsync());
    }
    _ = await host.NextPauseAsync();
    var before = host.Clock.GetUtcNow();

    host.Worker.SignalNewWork();
    await host.Script.ReachedAsync(6).WaitAsync(TimeSpan.FromSeconds(30));

    await Assert.That(host.Clock.GetUtcNow()).IsEqualTo(before).Because("a doorbell is proof the database answers again");
  }

  // ---- what used to be counted in claims ---------------------------------------------------------------

  [Test]
  public async Task WorkOfferedAgainAndAgain_IsReportedByHowLong_NotByHowManyClaimsAsync() {
    await using var host = new Host { Script = { Claim = _ => Outcome.SameWork } };
    var warnedAt = new List<int>();
    host.Logger.Warned = () => warnedAt.Add((int)(host.Clock.GetUtcNow() - host.Started).TotalSeconds);

    _ = await host.GapsAsync(claims: 330);

    await Assert.That(warnedAt).Count().IsEqualTo(2).Because("once when the stall is old enough, and again when it is four times as old");
    await Assert.That(warnedAt[0]).IsBetween(75, 78).Because("eight claims used to take over a minute; at one a second they take eight seconds");
    await Assert.That(warnedAt[1]).IsBetween(300, 312);
  }

  // ===== Helpers =====

  public enum Outcome { Nothing, NewWork, SameWork, Failure }

  private sealed class Host : IAsyncDisposable {
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);
    private readonly ServiceProvider _services;

    public Host(ClaimWorkerOptions? options = null, INotifySignalingGate? gate = null) {
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton<IWorkCoordinator>(Script);
      _services = services.BuildServiceProvider();
      Script.Clock = Clock;
      Started = Clock.GetUtcNow();
      Worker = new ClaimWorker(
        scopeFactory: _services.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new StubInstanceProvider(),
        notificationListener: new NoOpWorkNotificationListener(),
        options: Options.Create(options ?? new ClaimWorkerOptions()),
        logger: Logger,
        outboxChannel: new WorkChannelWriter(),
        inboxChannel: new InboxChannelWriter(),
        perspectiveChannel: new PerspectiveChannelWriter(),
        perspectiveDrainChannel: new PerspectiveDrainChannel(),
        outboxDrainChannel: new OutboxDrainChannel(),
        inboxDrainChannel: new InboxDrainChannel(),
        signalingGate: gate ?? new Gate(available: true),
        pinnedPool: NoOpPinnedConnectionPool.Instance,
        signalBus: new SignalBus(transports: [], pullSources: []),
        timeProvider: Clock);
      Worker.SpacingNapStarted += Clock.Announce;
      Worker.WakeWaitStarted += Clock.Announce;
    }

    public PauseClock Clock { get; } = new();
    public DateTimeOffset Started { get; }
    public ScriptedCoordinator Script { get; } = new();
    public StallLogger Logger { get; } = new();
    public ClaimWorker Worker { get; }
    /// <summary>Every pause <see cref="GapsAsync"/> let the loop finish, in milliseconds.</summary>
    public List<int> Pauses { get; } = [];

    public Task StartAsync() => Worker.StartAsync(CancellationToken.None);
    public async Task<int> NextPauseAsync() => await Clock.Pauses.Reader.ReadAsync().AsTask().WaitAsync(_patience);
    public void EndPause(int milliseconds) => Clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

    /// <summary>Runs the loop through <paramref name="claims"/> pauses and returns the milliseconds between its claims.</summary>
    public async Task<List<int>> GapsAsync(int claims) {
      await StartAsync();
      while (!Script.HasMade(claims + 1)) {
        var next = Clock.Pauses.Reader.ReadAsync().AsTask();
        _ = await Task.WhenAny(next, Script.ReachedAsync(claims + 1)).WaitAsync(_patience);
        if (next.IsCompleted) {
          Pauses.Add(await next);
          EndPause(Pauses[^1]);
        }
      }
      return Script.Gaps(claims);
    }

    public async ValueTask DisposeAsync() {
      await Worker.StopAsync(CancellationToken.None);
      Worker.Dispose();
      await _services.DisposeAsync();
    }
  }

  /// <summary>
  /// A fake clock that says when the loop has armed the timer of the pause it announced. The loop announces a pause just
  /// before it arms the timer, and time moved in between would be lost to that pause.
  /// </summary>
  private sealed class PauseClock : FakeTimeProvider {
    private int? _announced;

    public Channel<int> Pauses { get; } = Channel.CreateUnbounded<int>();

    public void Announce(int milliseconds) => _announced = milliseconds;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      if (period == Timeout.InfiniteTimeSpan && _announced is { } pause) {
        _announced = null;
        Pauses.Writer.TryWrite(pause);
      }
      return timer;
    }
  }

  private sealed class StallLogger : ILogger<ClaimWorker> {
    public Action? Warned { get; set; }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (eventId.Id is 92 or 94) {
        Warned?.Invoke();
      }
    }
  }

  private sealed class StubInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class Gate(bool available) : INotifySignalingGate {
    public bool IsAvailable => available;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* never raised */ } remove { /* never raised */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(available);
  }

  /// <summary>Answers each claim as the test scripted it, and notes when it was made on the fake clock.</summary>
  private sealed class ScriptedCoordinator : IWorkCoordinator {
    private readonly Lock _lock = new();
    private readonly Guid _stream = TrackedGuid.New();
    private readonly List<DateTimeOffset> _at = [];
    private readonly Dictionary<int, TaskCompletionSource> _waiters = [];

    public FakeTimeProvider Clock { get; set; } = null!;
    public Func<int, Outcome> Claim { get; set; } = static _ => Outcome.Nothing;
    public Action? AfterClaim { get; set; }

    public bool HasMade(int call) {
      lock (_lock) {
        return _at.Count >= call;
      }
    }

    public Task ReachedAsync(int call) {
      lock (_lock) {
        if (_at.Count >= call) {
          return Task.CompletedTask;
        }
        if (!_waiters.TryGetValue(call, out var waiter)) {
          _waiters[call] = waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return waiter.Task;
      }
    }

    public List<int> Gaps(int count) {
      lock (_lock) {
        return [.. _at.Zip(_at.Skip(1), static (a, b) => (int)(b - a).TotalMilliseconds).Take(count)];
      }
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      int call;
      TaskCompletionSource? waiter;
      lock (_lock) {
        _at.Add(Clock.GetUtcNow());
        call = _at.Count;
        _ = _waiters.Remove(call, out waiter);
      }
      waiter?.TrySetResult();
      var outcome = Claim(call);
      AfterClaim?.Invoke();
      if (outcome == Outcome.Failure) {
        throw new TimeoutException("the database does not answer");
      }
      Guid fresh = TrackedGuid.New();
      return Task.FromResult(new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = [],
        OutboxStreamIds = outcome switch { Outcome.NewWork => [fresh], Outcome.SameWork => [_stream], _ => [] },
      });
    }

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
