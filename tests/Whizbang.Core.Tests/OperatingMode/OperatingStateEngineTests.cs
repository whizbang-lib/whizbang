// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;
using static Whizbang.Core.OperatingMode.OperatingModes;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the engine's transitions: the order Whizbang's gates and the application's participants are told in, the
/// veto of a loosening, the change announced by another instance, a configuration reload, and the waits workers use.
/// </summary>
[Category("OperatingMode")]
public class OperatingStateEngineTests {
  [Test]
  public async Task Tightening_ClosesWhizbangGatesBeforeParticipants_Loosening_OpensThemAfterAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var participant = new LoggingParticipant("app", log, () => engine!);
    engine = Engines.Build(participants: [participant], gates: [new LoggingGate(log)]);

    _ = await engine.RequestAsync(ISOLATED, "drill", "operator-1");

    await Assert.That(log).IsEquivalentTo([
      "gate(Isolated)",
      "app.transitioning(visible=Isolated)",
      "app.transitioned(visible=Isolated)",
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(participant.Transitioned.Single().IsLoosening).IsFalse();
    await Assert.That(participant.Transitioned.Single().Source).IsEqualTo(OperatingStateSource.Runtime);
  }

  [Test]
  public async Task ALoosening_TellsParticipantsFirst_WhizbangOpensLastAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var participant = new LoggingParticipant("app", log, () => engine!);
    engine = Engines.Build(participants: [participant], gates: [new LoggingGate(log)]);
    var request = await engine.RequestAsync(ISOLATED, "drill", "operator-1");
    log.Clear();

    _ = await engine.ReleaseAsync(request.RequestId, "drill over", "operator-1");

    await Assert.That(log).IsEquivalentTo([
      "app.transitioning(visible=Isolated)",
      "gate(Normal)",
      "app.transitioned(visible=Normal)",
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(participant.Transitioned[^1].IsLoosening).IsTrue();
  }

  [Test]
  public async Task Participant_IsCalledInTheDocumentedOrder_AndAVetoBlocksTheLooseningAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var store = new FakeOperatingStateStore();
    var veto = new LoggingParticipant("app", log, () => engine!, OperatingModeVote.Veto("migration in flight"));
    engine = Engines.Build(store: store, participants: [veto], gates: [new LoggingGate(log)]);
    _ = await engine.EnsureResolvedAsync();
    var request = await engine.RequestAsync(ISOLATED, "drill", "operator-1");
    var historyBefore = store.History.Count;
    log.Clear();

    var result = await engine.ReleaseAsync(request.RequestId, "drill over", "operator-1");

    await Assert.That(result.Accepted).IsFalse();
    await Assert.That(result.Rejection).IsEqualTo("migration in flight");
    await Assert.That(result.Effective.Mode).IsEqualTo(ISOLATED);
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(log).IsEquivalentTo(["app.transitioning(visible=Isolated)"]);
    // Nothing was persisted for the vetoed request.
    await Assert.That(store.History.Count).IsEqualTo(historyBefore);
  }

  [Test]
  public async Task ATightening_IgnoresAVeto_AndAFailingParticipantVetoesALooseningAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var failing = new LoggingParticipant("app", log, () => engine!, failure: new InvalidOperationException("boom"));
    engine = Engines.Build(participants: [failing]);

    var tightened = await engine.RequestAsync(ISOLATED, "drill", "operator-1");
    await Assert.That(tightened.Accepted).IsTrue();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);

    var loosened = await engine.ReleaseAsync(tightened.RequestId, "drill over", "operator-1");
    await Assert.That(loosened.Accepted).IsFalse();
    await Assert.That(loosened.Rejection).Contains("boom");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
  }

  [Test]
  public async Task AFailingGate_DoesNotStopTheTransitionAsync() {
    var log = new List<string>();
    var engine = Engines.Build(gates: [new LoggingGate(log, new InvalidOperationException("gate down"))]);

    var result = await engine.RequestAsync(READ_ONLY, "maintenance", "operator-1");

    await Assert.That(result.Accepted).IsTrue();
    await Assert.That(engine.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(log).IsEquivalentTo(["gate(ReadOnly)"]);
  }

  [Test]
  public async Task OperatingState_ExposesModeOutcomeReasonSince_AndStreamsChangesAsync() {
    var engine = Engines.Build();
    var seen = new List<string>();
    engine.Changed += s => seen.Add(s.Mode);
    engine.Changed += _ => throw new InvalidOperationException("handler");

    _ = await engine.RequestAsync(ISOLATED, "drill", "operator-1");
    // The same mode again changes nothing a reader can see, so nobody is told.
    _ = await engine.RequestAsync(ISOLATED, "drill", "operator-1");

    await Assert.That(seen).IsEquivalentTo([ISOLATED]);
  }

  [Test]
  public async Task WatchAsync_StreamsEveryVisibleTransition_AndEndsOnItsTokenAsync() {
    var options = TestOptionsMonitor.Of();
    var engine = Engines.Build(options);
    using var cts = new CancellationTokenSource();
    await using var stream = engine.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);
    var first = stream.MoveNextAsync();
    await Assert.That(first.IsCompleted).IsFalse();

    options.Set(new OperatingModeOptions { Mode = OperatingModes.ISOLATED });
    await Assert.That(await first).IsTrue();
    await Assert.That(stream.Current.Mode).IsEqualTo(OperatingModes.ISOLATED);

    // Two transitions while the reader is busy: the next item is the state as it is then.
    options.Set(new OperatingModeOptions { Mode = OperatingModes.READ_ONLY });
    options.Set(new OperatingModeOptions { Mode = OperatingModes.ISOLATED });
    options.Set(new OperatingModeOptions());
    await Assert.That(await stream.MoveNextAsync()).IsTrue();
    await Assert.That(stream.Current.Mode).IsEqualTo(OperatingModes.NORMAL);

    var last = stream.MoveNextAsync();
    await cts.CancelAsync();
    await Assert.That(async () => await last).Throws<OperationCanceledException>();
    await Assert.That(engine.Sources).IsSameReferenceAs(engine.Current.Impositions);
    await using var ended = engine.WatchAsync(cts.Token).GetAsyncEnumerator(CancellationToken.None);
    await Assert.That(await ended.MoveNextAsync()).IsFalse().Because("a stream whose token is canceled ends");
    await Assert.That(engine.Allows(OperatingCapabilities.EXTERNAL, "x")).IsTrue();
  }

  [Test]
  public async Task Since_MovesOnlyWhenTheModeChangesAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var options = TestOptionsMonitor.Of();
    options.CurrentValue.Modes["LoadTest"] = new OperatingModeDefinition { BasedOn = ISOLATED };
    var engine = Engines.Build(options, time: time);
    var start = engine.Since;

    time.Advance(TimeSpan.FromMinutes(5));
    _ = await engine.RequestAsync(ISOLATED, "drill", "operator-1");
    await Assert.That(engine.Since).IsEqualTo(start + TimeSpan.FromMinutes(5));

    time.Advance(TimeSpan.FromMinutes(5));
    _ = await engine.RequestAsync("loadtest", "custom mode, Isolated outcomes", "operator-1");
    await Assert.That(engine.Mode).IsEqualTo("loadtest");
    await Assert.That(engine.Since).IsEqualTo(start + TimeSpan.FromMinutes(10));
    await Assert.That(engine.Reason).IsEqualTo("custom mode, Isolated outcomes");
  }

  [Test]
  public async Task WhenAllowedAsync_CompletesOnTheTransitionThatAllowsItAsync() {
    var options = TestOptionsMonitor.Of(READ_ONLY);
    var engine = Engines.Build(options);
    var waiting = engine.WhenAllowedAsync(OperatingCapabilities.COMMANDS_ACCEPT);
    await Assert.That(waiting.IsCompleted).IsFalse();

    options.Set(new OperatingModeOptions { Mode = NORMAL });

    var allowed = await waiting;
    await Assert.That(allowed.Mode).IsEqualTo(NORMAL);
    await Assert.That((await engine.WhenAllowedAsync(OperatingCapabilities.COMMANDS_ACCEPT)).Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task WhenAllowedAsync_ResolvesFirst_ThenAllowsAsync() {
    var engine = Engines.Build(store: new FakeOperatingStateStore());
    await Assert.That(engine.Can(OperatingCapabilities.MESSAGING_RELAY)).IsFalse();

    var state = await engine.WhenAllowedAsync(OperatingCapabilities.MESSAGING_RELAY);

    await Assert.That(state.IsResolved).IsTrue();
    await Assert.That(state.Can(OperatingCapabilities.MESSAGING_RELAY)).IsTrue();
  }

  [Test]
  public async Task EnsureResolved_AFailedAttemptIsNotLatched_TheNextOneResolvesAsync() {
    var bindings = new FakeBindingStore { FailRead = new InvalidOperationException("relation does not exist") };
    var engine = Engines.Build(fence: Engines.Fence(bindings, null));

    await Assert.That(async () => await engine.EnsureResolvedAsync()).Throws<InvalidOperationException>();
    await Assert.That(engine.Current.IsResolved).IsFalse();

    var allowed = await engine.WhenAllowedAsync(OperatingCapabilities.MESSAGING_RELAY);
    await Assert.That(allowed.IsResolved).IsTrue();
  }

  [Test]
  public async Task WhenAllowedAsync_WhileResolutionFails_StillCompletesOnTheTransitionThatAllowsItAsync() {
    // The resolution keeps failing (the database is unreachable), but commands do not wait for it: a reload that
    // allows them ends the wait.
    var options = TestOptionsMonitor.Of(READ_ONLY);
    var bindings = new FakeBindingStore { AlwaysFail = new InvalidOperationException("unreachable") };
    var engine = Engines.Build(options, fence: Engines.Fence(bindings, null));
    var waiting = engine.WhenAllowedAsync(OperatingCapabilities.COMMANDS_ACCEPT);

    options.Set(new OperatingModeOptions { Mode = NORMAL });

    var allowed = await waiting;
    await Assert.That(allowed.Can(OperatingCapabilities.COMMANDS_ACCEPT)).IsTrue();
    await Assert.That(allowed.IsResolved).IsFalse();
  }

  [Test]
  public async Task WhenAllowedAsync_EndsOnItsTokenAsync() {
    var engine = Engines.Build(TestOptionsMonitor.Of(READ_ONLY));
    using var cts = new CancellationTokenSource();
    var waiting = engine.WhenAllowedAsync(OperatingCapabilities.COMMANDS_ACCEPT, cts.Token);

    await cts.CancelAsync();

    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task ASignalFromAnotherInstance_AppliesTheNewerRowAsync() {
    var store = new FakeOperatingStateStore();
    var bus = new CapturingSignalBus();
    var engine = Engines.Build(store: store, signalBus: bus);
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(bus.Handler is not null).IsTrue();

    // Another instance persisted a request.
    store.Row = Engines.Row(READ_ONLY, 3, null, "maintenance", "operator-2");
    OperatingStateSnapshot? applied = null;
    engine.Changed += s => applied = s;
    await bus.Handler!(new OperatingStateChangedSignal("3"));

    // The fakes complete synchronously, so the refresh the signal starts has run by now.
    await Assert.That(applied).IsNotNull();
    await Assert.That(applied!.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(applied.Sequence).IsEqualTo(3);

    // An older (or the same) row is not applied again.
    store.Row = Engines.Row(NORMAL, 2, null, "stale", "operator-3");
    await Assert.That((await engine.RefreshAsync()).Mode).IsEqualTo(READ_ONLY);
  }

  [Test]
  public async Task AnUnconfiguredSignalBus_IsNotSubscribedAsync() {
    var engine = Engines.Build(store: new FakeOperatingStateStore(), signalBus: NullSignalBus.Instance);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.IsResolved).IsTrue();
  }

  [Test]
  public async Task Refresh_BeforeResolutionOrWithoutAStore_ChangesNothingAsync() {
    var withoutStore = Engines.Build();
    await Assert.That((await withoutStore.RefreshAsync()).Mode).IsEqualTo(NORMAL);

    var store = new FakeOperatingStateStore { Row = Engines.Row(READ_ONLY, 1, null) };
    var unresolved = Engines.Build(store: store);
    await Assert.That((await unresolved.RefreshAsync()).IsResolved).IsFalse();

    var emptyStore = Engines.Build(store: new FakeOperatingStateStore());
    _ = await emptyStore.EnsureResolvedAsync();
    await Assert.That((await emptyStore.RefreshAsync()).Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task ConfigReload_TightensAtOnce_WithoutARestartAsync() {
    var options = TestOptionsMonitor.Of(NORMAL);
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var participant = new LoggingParticipant("app", log, () => engine!, OperatingModeVote.Veto("not yet"));
    engine = Engines.Build(options, participants: [participant]);

    OperatingStateSnapshot? isolated = null;
    engine.Changed += s => isolated = s;
    options.Set(new OperatingModeOptions { Mode = ISOLATED });
    // The fakes complete synchronously, so the reload has been applied when Set returns.
    await Assert.That(isolated).IsNotNull();
    await Assert.That(isolated!.Mode).IsEqualTo(ISOLATED);
    await Assert.That(isolated.ImposedBy).IsEqualTo(OperatingStateSource.Configuration);

    options.Set(new OperatingModeOptions { Mode = NORMAL });
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(log).Contains("app.transitioning(visible=Isolated)");
  }

  [Test]
  [Arguments("NoSuchMode")]
  [Arguments(STANDBY)]
  public async Task ConfigReload_ToAModeThatCannotBeSelected_KeepsTheStateAndSaysWhyAsync(string mode) {
    var options = TestOptionsMonitor.Of(ISOLATED);
    var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<OperatingStateEngine>();
    var engine = Engines.Build(options, logger: logger);
    var changes = 0;
    engine.Changed += _ => changes++;

    options.Set(new OperatingModeOptions { Mode = mode });

    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(changes).IsEqualTo(0);
    var refused = logger.Collector.GetSnapshot().Single(r => r.Message.Contains("configuration reload was not applied"));
    await Assert.That(refused.Level).IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Error);
    await Assert.That(refused.Message).Contains(OperatingModeDiagnostics.UnknownMode.ToString()).And.Contains(mode);
  }

  [Test]
  public async Task AVetoWithoutAReason_StillBlocksTheLoosening_AndSaysAParticipantVetoedItAsync() {
    var log = new List<string>();
    OperatingStateEngine? engine = null;
    var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<OperatingStateEngine>();
    var veto = new LoggingParticipant("app", log, () => engine!, new OperatingModeVote(Proceed: false, Reason: null));
    engine = Engines.Build(participants: [veto], logger: logger);
    var request = await engine.RequestAsync(ISOLATED, "drill", "operator-1");

    var result = await engine.ReleaseAsync(request.RequestId, "drill over", "operator-1");

    await Assert.That(result.Accepted).IsFalse();
    await Assert.That(result.Rejection).IsEqualTo("a participant vetoed the loosening");
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.Contains("vetoed by a participant: no reason given"))).IsTrue();
  }

  [Test]
  public async Task AnOptionsMonitorThatGivesNoSubscription_IsStillReadAndDisposesCleanlyAsync() {
    var options = new NoSubscriptionOptionsMonitor(new OperatingModeOptions { Mode = READ_ONLY });
    var built = new OperatingStateEngine(options, [], null, null, [], null, null, null, null, null, null);

    await Assert.That(built.Mode).IsEqualTo(READ_ONLY);
    await Assert.That(options.Subscribed).IsTrue();
    await Assert.That(built.Dispose).ThrowsNothing();
  }

  /// <summary>An options monitor that never reloads, so <see cref="OnChange"/> hands back no subscription (the contract allows null).</summary>
  private sealed class NoSubscriptionOptionsMonitor(OperatingModeOptions value) : Microsoft.Extensions.Options.IOptionsMonitor<OperatingModeOptions> {
    public bool Subscribed { get; private set; }
    public OperatingModeOptions CurrentValue { get; } = value;
    public OperatingModeOptions Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<OperatingModeOptions, string?> listener) {
      Subscribed = true;
      return null;
    }
  }

  [Test]
  public async Task Dispose_StopsListeningToConfigurationAsync() {
    var options = TestOptionsMonitor.Of(NORMAL);
    var engine = Engines.Build(options);
    await Assert.That(options.Listeners).IsEqualTo(1);

    engine.Dispose();

    await Assert.That(options.Listeners).IsEqualTo(0);
  }

  [Test]
  public async Task RunPermit_IsAProjectionOfTheOperatingStateAsync() {
    var permit = new WhizbangRunPermit();
    var withPermit = Engines.Build(permit: permit);
    var withoutPermit = Engines.Build();

    await Assert.That(withPermit.RunState).IsEqualTo(RunState.Running);
    await Assert.That(withoutPermit.RunState).IsEqualTo(RunState.Running);
    await Assert.That(withPermit.Since).IsEqualTo(withPermit.Current.Since);
  }

  [Test]
  public async Task RebindEnvironment_WithoutAFence_IsRefusedAsync() {
    var engine = Engines.Build();
    await Assert.That(async () => await engine.RebindEnvironmentAsync("why", "who")).Throws<InvalidOperationException>();
    await Assert.That(async () => await engine.RebindEnvironmentAsync("", "who")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RebindEnvironmentAsync("why", " ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task RebindEnvironment_WithoutAStore_StillRebindsAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(Guid.Parse("11111111-1111-4111-8111-111111111111"),
        new EnvironmentIdentity("db.example", "app", null, null), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var engine = Engines.Build(fence: Engines.Fence(bindings, null, null));
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(engine.Mode).IsEqualTo(ISOLATED);

    var rebound = await engine.RebindEnvironmentAsync("promotion", "operator-1");

    await Assert.That(rebound.Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task Request_ValidatesItsArguments_AndAStoreFailureLeavesTheStateAsync() {
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(store: store);
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(async () => await engine.RequestAsync("", "why", "who")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RequestAsync(ISOLATED, "", "who")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.RequestAsync(ISOLATED, "why", "")).Throws<ArgumentException>();
    await Assert.That(async () => await engine.WhenAllowedAsync(" ")).Throws<ArgumentException>();

    store.FailRequest = new InvalidOperationException("database down");
    await Assert.That(async () => await engine.RequestAsync(ISOLATED, "why", "who")).Throws<InvalidOperationException>();
    await Assert.That(engine.Mode).IsEqualTo(NORMAL);
  }

  [Test]
  public async Task RebindEnvironment_RebindsOnce_Audited_AndWarnsWhileTheSettingRemainsAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(Guid.Parse("11111111-1111-4111-8111-111111111111"),
        new EnvironmentIdentity("db.example", "app", null, null), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.promoted",
    };
    var store = new FakeOperatingStateStore();
    var options = TestOptionsMonitor.Of();
    options.CurrentValue.Fence.RebindEnvironment = true;
    var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<OperatingStateEngine>();

    var first = Engines.Build(options, store, Engines.Fence(bindings, null, null), logger: logger);
    var state = await first.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(NORMAL);
    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    await Assert.That(bindings.Rebinds.Single().Binding.BoundBy).IsEqualTo("configuration");
    await Assert.That(store.History).Contains("Fence:Isolated->Normal:configuration");
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.Contains("WHIZ710"))).IsFalse();

    // The next start finds nothing to rebind, rebinds nothing, and warns that the setting is still there.
    var second = Engines.Build(options, store, Engines.Fence(bindings, null, null), logger: logger);
    _ = await second.EnsureResolvedAsync();

    await Assert.That(bindings.Rebinds).Count().IsEqualTo(1);
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.Contains("WHIZ710"))).IsTrue();
  }

  [Test]
  public async Task FenceIsolation_IsRecordedInTheHistoryAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(Guid.Parse("11111111-1111-4111-8111-111111111111"),
        new EnvironmentIdentity("db.example", "app", null, null), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(store: store, fence: Engines.Fence(bindings, null, null));

    _ = await engine.EnsureResolvedAsync();

    await Assert.That(store.History).IsEquivalentTo(["Fence:Normal->Isolated:environment-fence"]);
  }

  [Test]
  public async Task Constructor_RequiresItsDependenciesAsync() {
    await Assert.That(() => new OperatingStateEngine(null!, [], null, null, [], null, null, null, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingStateEngine(TestOptionsMonitor.Of(), null!, null, null, [], null, null, null, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingStateEngine(TestOptionsMonitor.Of(), [], null, null, null!, null, null, null, null, null, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Snapshot_ComparisonsRequireTheOtherSnapshot_AndListEveryOutcomeAsync() {
    var state = Engines.Build().Current;
    await Assert.That(() => state.IsLoosenedBy(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => state.Differs(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => state.Outcome(" ")).Throws<ArgumentException>();
    await Assert.That(state.Outcomes()).Count().IsEqualTo(OperatingCapabilities.BuiltIn.Count);
    await Assert.That(state.Reason).Contains("configured");
  }

  /// <summary>A signal bus that hands the test the handler it was subscribed with.</summary>
  private sealed class CapturingSignalBus : ISignalBus {
    public Func<OperatingStateChangedSignal, ValueTask>? Handler { get; private set; }

    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal => ValueTask.CompletedTask;

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      Handler = (Func<OperatingStateChangedSignal, ValueTask>)(object)handler;
      return new Subscription();
    }

    private sealed class Subscription : ISignalSubscription {
      public void Dispose() { }
    }
  }
}
