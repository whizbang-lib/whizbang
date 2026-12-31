// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Serialization;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.Temporal;
using Whizbang.Core.Versioning;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Core.Component.Tests.StorageChanges;

/// <summary>
/// #3241: at start each polled source has its schedule registered, and a schedule whose source is no longer configured is
/// canceled, but only while every instance online runs one version; until then, and after a failure, the scheduler looks
/// again every poll interval. The clock is the test's, and every wait is on the scheduler's own signals.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangePollScheduler.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#a-source-that-is-removed</docs>
public class StorageChangePollSchedulerTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);
  private static readonly VersionSighting _current = new("2.0.0", "10.0.0");

  private sealed class Harness {
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
    public StorageChangeOptions Options { get; } = new() { PollInterval = TimeSpan.FromSeconds(90), PollRunRetention = TimeSpan.FromDays(3) };
    public Schedules Schedules { get; } = new();
    public Fleet Online { get; } = new();
    public FakeLogger<StorageChangePollScheduler> Log { get; } = new();
    public bool HasEngine { get; init; } = true;
    public bool HasFleet { get; init; } = true;

    public StorageChangePollScheduler Scheduler(params string[] sources) {
      foreach (var source in sources) {
        Options.Watches[source] = new StorageChangeWatch { Source = source };
      }
      var options = Microsoft.Extensions.Options.Options.Create(Options);
      var services = new StorageChangeSaveServices(new InMemoryStorageChangeLedger(), new NoPublisher(),
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
      var poller = new StorageChangePoller(
        sources.Select(static s => new InMemoryStorageChangeSource(s, capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable)),
        options, services, Time, null);
      return new StorageChangePollScheduler(poller, options, () => HasEngine ? Schedules : null, () => HasFleet ? Online : null, Time, Log);
    }

    public IEnumerable<string> Logged => Log.Collector.GetSnapshot().Select(static r => r.Message);
  }

  private sealed class NoPublisher : IStorageChangePublisher {
    public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) => throw new NotSupportedException();
  }

  /// <summary>The versions online: the current one on two instances, until a test says otherwise.</summary>
  private sealed class Fleet : IOnlineVersionReader {
    public IReadOnlyList<VersionSighting> Versions { get; set; } = [_current, _current];

    public Task<IReadOnlyList<VersionSighting>> ReadOnlineAsync(CancellationToken cancellationToken) => Task.FromResult(Versions);
  }

  /// <summary>The temporal engine's schedules, in memory.</summary>
  private sealed class Schedules : IScheduleManager {
    public List<ScheduleDefinition> Created { get; } = [];
    public List<ScheduleSummary> Stored { get; } = [];
    public List<Guid> Canceled { get; } = [];
    public Func<ScheduleDefinition, Exception?> FailCreate { get; set; } = static _ => null;
    public bool AlreadyCanceled { get; set; }

    public ScheduleSummary Store(string? key, ScheduleStatus status = ScheduleStatus.Active) {
      var summary = new ScheduleSummary(Guid.CreateVersion7(), key, status);
      Stored.Add(summary);
      return summary;
    }

    public Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) {
      if (FailCreate(definition) is { } failure) {
        return Task.FromException<ScheduleHandle>(failure);
      }
      Created.Add(definition);
      Store(definition.Key);
      return Task.FromResult(new ScheduleHandle(Guid.CreateVersion7(), DateTimeOffset.UnixEpoch, WasCreated: true));
    }

    public Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<ScheduleSummary>>(pinnedId == StorageChangePollDue.PinnedTypeId ? [.. Stored] : []);

    public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) {
      Canceled.Add(scheduleId);
      return Task.FromResult(!AlreadyCanceled);
    }

    public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ScheduleUpdateResult?> UpdateAsync(
        Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private static async Task _runToEndAsync(StorageChangePollScheduler scheduler) {
    await scheduler.StartAsync(CancellationToken.None);
    await scheduler.ExecuteTask!.WaitAsync(_deadline);
  }

  /// <summary>Starts the scheduler and returns once it waits to look again.</summary>
  private static async Task _runToAWaitAsync(StorageChangePollScheduler scheduler) {
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    scheduler.WaitingToLookAgain += () => waiting.TrySetResult();
    await scheduler.StartAsync(CancellationToken.None);
    await waiting.Task.WaitAsync(_deadline);
  }

  [Test]
  public async Task Start_RegistersOneScheduleForEachPolledSource_ThatSkipsWhileATickIsPending_AndKeepsItsRunsAsync() {
    var harness = new Harness();
    using var scheduler = harness.Scheduler("feed-a", "feed-b");

    await _runToEndAsync(scheduler);

    var schedule = harness.Schedules.Created.Single(static d => d.Key == "wh-storage-change-poll:feed-a");
    var type = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(StorageChangePollDue));
    await Assert.That(harness.Schedules.Created.Select(static d => d.Key!)).IsEquivalentTo(["wh-storage-change-poll:feed-a", "wh-storage-change-poll:feed-b"]);
    await Assert.That((schedule.Kind, schedule.Interval)).IsEqualTo((RecurrenceKind.Interval, TimeSpan.FromSeconds(90)));
    await Assert.That(schedule.StartAt).IsNull().Because("a start of its own would make every start of an instance a new definition");
    await Assert.That(schedule.SkipWhilePending).IsTrue();
    await Assert.That(schedule.RunRetention).IsEqualTo(TimeSpan.FromDays(3));
    await Assert.That(schedule.StreamId).IsEqualTo(StorageChangePollDue.StreamFor("feed-a"));
    await Assert.That(schedule.PartitionNumber).IsNull().Because("the schedules spread as their streams do");
    await Assert.That(schedule.EventType).IsEqualTo(TypeNameFormatter.Format(typeof(StorageChangePollDue)));
    await Assert.That(schedule.AuthorityPrincipalId).IsEqualTo(StorageChangePollScheduler.Authority);
    await Assert.That(JsonSerializer.Deserialize(schedule.EventDataJson!, type)).IsEqualTo(StorageChangePollDue.For("feed-a"));
    await Assert.That(harness.Schedules.Canceled).IsEmpty();
    await Assert.That(scheduler.DbMechanism).IsSameReferenceAs(Observability.DbMechanism.StorageChanges);
  }

  [Test]
  public async Task ALeftoverSchedule_IsCanceled_WhenEveryInstanceOnlineRunsOneVersionAsync() {
    var harness = new Harness();
    var active = harness.Schedules.Store("wh-storage-change-poll:gone");
    var paused = harness.Schedules.Store("wh-storage-change-poll:paused", ScheduleStatus.Paused);
    harness.Schedules.Store("wh-storage-change-poll:ended", ScheduleStatus.Canceled);
    harness.Schedules.Store("wh-storage-change-poll:done", ScheduleStatus.Completed);
    harness.Schedules.Store("the-applications-own");
    harness.Schedules.Store(key: null);
    using var scheduler = harness.Scheduler("feed");

    await _runToEndAsync(scheduler);

    await Assert.That(harness.Schedules.Canceled).IsEquivalentTo([active.ScheduleId, paused.ScheduleId])
      .Because("only what this class registered, for a source no longer configured, and that can still fire");
    await Assert.That(harness.Logged.Count(static m => m.Contains("it is canceled", StringComparison.Ordinal))).IsEqualTo(2);
  }

  [Test]
  public async Task WithNoWatchLeft_ItsSchedulesAreStillFoundAndCanceledAsync() {
    var harness = new Harness();
    var leftover = harness.Schedules.Store("wh-storage-change-poll:gone");
    harness.Schedules.AlreadyCanceled = true;
    using var scheduler = harness.Scheduler();

    await _runToEndAsync(scheduler);

    await Assert.That(harness.Schedules.Created).IsEmpty();
    await Assert.That(harness.Schedules.Canceled).IsEquivalentTo([leftover.ScheduleId]);
    await Assert.That(harness.Logged).IsEmpty().Because("another instance canceled it first, and said so");
  }

  [Test]
  [Arguments("1.0.0", "10.0.0")]
  [Arguments("2.0.0", "9.0.0")]
  public async Task ALeftoverSchedule_IsKept_WhileAnotherVersionIsOnline_AndCanceledOnceItIsGoneAsync(string library, string application) {
    var harness = new Harness();
    var leftover = harness.Schedules.Store("wh-storage-change-poll:gone");
    harness.Online.Versions = [_current, new VersionSighting(library, application)];
    using var scheduler = harness.Scheduler("feed");

    await _runToAWaitAsync(scheduler);
    var canceledWhileMixed = harness.Schedules.Canceled.Count;
    harness.Online.Versions = [_current];
    harness.Time.Advance(TimeSpan.FromSeconds(90));
    await scheduler.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That(canceledWhileMixed).IsEqualTo(0).Because("the source may be one the other version has just added");
    await Assert.That(harness.Logged).Contains(static m => m.Contains("'wh-storage-change-poll:gone' reads a source this instance does not configure", StringComparison.Ordinal));
    await Assert.That(harness.Schedules.Canceled).IsEquivalentTo([leftover.ScheduleId]);
    await Assert.That(harness.Schedules.Created.Count).IsEqualTo(1).Because("a second look registers nothing again");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ALeftoverSchedule_IsKept_WhenNobodyCanSayWhatIsOnlineAsync(bool hasFleet) {
    var harness = new Harness { HasFleet = hasFleet };
    harness.Schedules.Store("wh-storage-change-poll:gone");
    harness.Online.Versions = [];
    using var scheduler = harness.Scheduler();

    await _runToAWaitAsync(scheduler);
    await scheduler.StopAsync(CancellationToken.None);

    await Assert.That(harness.Schedules.Canceled).IsEmpty();
    await Assert.That(scheduler.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("a stop during the wait ends it quietly");
  }

  [Test]
  public async Task ARegistrationThatFails_IsLogged_AndTriedAgain_WithoutRepeatingTheOnesThatWorkedAsync() {
    var harness = new Harness();
    harness.Schedules.FailCreate = static d => d.Key!.EndsWith("feed-b", StringComparison.Ordinal) ? new TimeoutException("the database is away") : null;
    using var scheduler = harness.Scheduler("feed-a", "feed-b");

    await _runToAWaitAsync(scheduler);
    var failure = harness.Log.Collector.GetSnapshot().Single(static r => r.Level == LogLevel.Warning);
    harness.Schedules.FailCreate = static _ => null;
    harness.Time.Advance(TimeSpan.FromSeconds(90));
    await scheduler.ExecuteTask!.WaitAsync(_deadline);

    await Assert.That(failure.Exception).IsTypeOf<TimeoutException>();
    await Assert.That(harness.Schedules.Created.Select(static d => d.Key!)).IsEquivalentTo(
      ["wh-storage-change-poll:feed-a", "wh-storage-change-poll:feed-b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStopWhileRegistering_IsNotReportedAsAFailureAsync() {
    var harness = new Harness();
    using var stop = new CancellationTokenSource();
    harness.Schedules.FailCreate = _ => {
      stop.Cancel();
      return new OperationCanceledException(stop.Token);
    };
    using var scheduler = harness.Scheduler("feed");

    await scheduler.StartAsync(stop.Token);
    await Assert.That(async () => await scheduler.ExecuteTask!.WaitAsync(_deadline)).Throws<OperationCanceledException>();

    await Assert.That(harness.Logged).IsEmpty();
  }

  [Test]
  public async Task WithoutTheTemporalEngine_ThereIsNothingToDoAsync() {
    var harness = new Harness { HasEngine = false };
    using var scheduler = harness.Scheduler("feed");

    await _runToEndAsync(scheduler);

    await Assert.That(harness.Schedules.Created).IsEmpty();
  }

  [Test]
  public async Task Constructor_RefusesAMissingPart_AndRunsWithoutAClockOrALoggerAsync() {
    var harness = new Harness();
    var options = Options.Create(harness.Options);
    var services = new StorageChangeSaveServices(new InMemoryStorageChangeLedger(), new NoPublisher(),
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    var poller = new StorageChangePoller([], options, services, null, null);

    await Assert.That(() => new StorageChangePollScheduler(null!, options, static () => null, static () => null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangePollScheduler(poller, null!, static () => null, static () => null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangePollScheduler(poller, options, null!, static () => null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangePollScheduler(poller, options, static () => null, null!, null, null)).Throws<ArgumentNullException>();
    using var bare = new StorageChangePollScheduler(poller, options, static () => null, static () => null, null, null);
    await _runToEndAsync(bare);
  }
}
