// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Sagas.Generated;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Observability;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Every saga declares how long a run may go without an outcome, and a run that reaches it is abandoned (#2693,
/// decisions 13 and 14 of the closing-the-books design): the deadline is armed once at initiation, fixed from it, and
/// when it arrives on a run that is still not final the run is abandoned under the finality claim, rolled back for every
/// saga, refused new work and closed once its in-flight items are quiet.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaAbandonRegistry.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaAbandonedEvent.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaAbandonDeadlineEvent.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaOptions.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaAbandonmentTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _twoDays = TimeSpan.FromDays(2);

  /// <summary>
  /// A run that reaches its deadline with no outcome is abandoned under the finality claim, rolled back with the reason,
  /// counted, refused new work, and closed with status <see cref="SagaStatus.Abandoned"/> once its items are quiet.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  [Test]
  public async Task Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync() {
    var meterFactory = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
    var metrics = new SagaMetrics(new WhizbangMetrics(meterFactory: meterFactory));
    var (svc, emitter, clock) = _build(metrics: metrics);
    var (listener, counted) = _listen(metrics.RunsAbandoned);
    using var _ = listener;
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a", "b"], null, CancellationToken.None);
    var deadline = emitter.Published.OfType<SagaAbandonDeadlineEvent>().Single();

    await Assert.That(emitter.Scheduled[deadline]).IsEqualTo(_start + _twoDays).Because("the deadline is fixed from the run's initiation");
    await Assert.That((deadline.SagaName, deadline.StreamId, deadline.EntityId, deadline.AbandonAfter, deadline.InitiatedAt))
      .IsEqualTo((svc.Name, ctx.SagaId, ctx.EntityId, _twoDays, _start));

    clock.Advance(_twoDays);
    var before = emitter.Published.Count;
    var abandonedNow = await svc.AbandonAtDeadlineAsync(deadline, CancellationToken.None);

    await Assert.That(abandonedNow).IsTrue();
    var decided = emitter.Published.Skip(before).ToList();
    var abandoned = await Assert.That(decided[0]).IsTypeOf<SagaAbandonedEvent>();
    await Assert.That((abandoned!.StreamId, abandoned.AbandonAfter, abandoned.InitiatedAt, abandoned.AbandonedAt))
      .IsEqualTo((ctx.SagaId, _twoDays, _start, _start + _twoDays));
    await Assert.That(emitter.Claims.Rows.Single(r => r.Key == SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId)).ClaimedBy)
      .IsEqualTo(SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Abandoned));
    var rolledBack = await Assert.That(decided[1]).IsTypeOf<SagaRolledBackEvent>();
    await Assert.That(rolledBack!.FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Abandoned);
    await Assert.That(rolledBack.Reason).Contains("abandon timeframe");
    var tick = await Assert.That(decided[2]).IsTypeOf<SagaCompletionWatchdogTickEvent>();
    await Assert.That(emitter.Scheduled[tick!]).IsEqualTo(_start + _twoDays + TimeSpan.FromSeconds(30));
    await Assert.That(decided.OfType<SagaClosedEvent>()).IsEmpty().Because("in-flight items may still be finishing");
    listener.RecordObservableInstruments();
    await Assert.That(counted.Count).IsEqualTo(1);
    await Assert.That(counted[0]).IsEqualTo((1L, (string?)svc.Name));
    await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>().Because("an abandoned run refuses new work");

    clock.Advance(TimeSpan.FromSeconds(30));
    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick!, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That((closed.FinalStatus, closed.Outcome, closed.AbandonAfter)).IsEqualTo((SagaStatus.Abandoned, (SagaOutcome?)SagaOutcome.Rollback, (TimeSpan?)_twoDays));
    await Assert.That(closed.Reason).Contains("abandon timeframe");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>
  /// A deadline that arrives on a run whose ending is already decided, or whose books are closed, does nothing: the
  /// run keeps its ending, and nothing is published or counted.
  /// </summary>
  /// <param name="state">"completed" for a run that completed and closed, "final" for one canceled but not closed.</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  [Test]
  [Arguments("completed")]
  [Arguments("final")]
  public async Task Deadline_RunAlreadyFinal_DoesNothingAsync(string state) {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    if (state == "completed") {
      await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    } else {
      await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
        SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);
    }
    var published = emitter.Published.Count;

    var abandoned = await svc.AbandonAtDeadlineAsync(_deadline(svc, ctx), CancellationToken.None);

    await Assert.That(abandoned).IsFalse();
    await Assert.That(emitter.Published.Count).IsEqualTo(published);
    await Assert.That((int)await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsGreaterThanOrEqualTo((int)SagaRunState.Final);
  }

  /// <summary>An initiation delivered twice arms one deadline: the deadline claim takes it once.</summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  /// <docs>fundamentals/sagas/closing-the-books#design-deadline-is-an-event</docs>
  [Test]
  public async Task Deadline_ArmedOnceAcrossRedeliveredInitiationAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaAbandonDeadlineEvent>().Count()).IsEqualTo(1);
    await Assert.That(emitter.Claims.IsHeld(SagaDeadlineGuard.ClaimKey(svc.Name, ctx.SagaId))).IsTrue();
  }

  /// <summary>
  /// A run open since before deadlines existed has none; the first watchdog tick that finds it still open arms it, from
  /// the initiation its projection records, and a later tick arms nothing more.
  /// </summary>
  [Test]
  public async Task Deadline_RunOpenAtDeploy_IsArmedByTheFirstTickAsync() {
    var initiated = _start - TimeSpan.FromDays(1);
    var projection = new BaseSagaModel { TotalItems = 2, Status = SagaStatus.Running, CreatedAt = initiated, UpdatedAt = initiated };
    var (svc, emitter, _) = _build(projection: projection);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    projection.Id = ctx.SagaId;
    var tick = new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId };

    var first = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);
    var second = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That((first, second)).IsEqualTo((WatchdogTickOutcome.ReArmed, WatchdogTickOutcome.ReArmed));
    var deadline = emitter.Published.OfType<SagaAbandonDeadlineEvent>().Single();
    await Assert.That(deadline.InitiatedAt).IsEqualTo(initiated);
    await Assert.That(emitter.Scheduled[deadline]).IsEqualTo(initiated + _twoDays)
      .Because("the timeframe runs from the run's initiation, not from the deploy");
  }

  /// <summary>A run open at deploy whose projection does not say when it started is held to the timeframe from now.</summary>
  [Test]
  public async Task Deadline_RunOpenAtDeploy_NoInitiationRecorded_IsArmedFromNowAsync() {
    var projection = new BaseSagaModel { TotalItems = 2, Status = SagaStatus.Running };
    var (svc, emitter, _) = _build(projection: projection);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    projection.Id = ctx.SagaId;

    await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    var deadline = emitter.Published.OfType<SagaAbandonDeadlineEvent>().Single();
    await Assert.That(emitter.Scheduled[deadline]).IsEqualTo(_start + _twoDays);
  }

  /// <summary>
  /// A saga with no timeframe anywhere (a service built outside the host's registration) arms no deadline; the host's
  /// start check and the build rule are what keep a real saga from being in that state.
  /// </summary>
  [Test]
  public async Task Deadline_SagaWithNoTimeframe_ArmsNoneAsync() {
    var (svc, emitter, _) = _build(declare: false);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaAbandonDeadlineEvent>()).IsEmpty();
  }

  /// <summary>
  /// An abandoned run is rolled back for every saga, including one that did not declare <c>[SignalsOutcome]</c>: a run
  /// stopped by its deadline left effects nothing will finish.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  [Test]
  public async Task Abandonment_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.AbandonAtDeadlineAsync(_deadline(svc, ctx), CancellationToken.None);

    await Assert.That(SagaOutcomeRegistry.For(svc.Name)).IsNull().Because("the precondition: the saga signals no outcome");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Single().FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Abandoned);
  }

  /// <summary>A closed run is never abandoned, even once its finality claim was pruned on the claim retention.</summary>
  [Test]
  public async Task Deadline_ClosedRunWithItsFinalityClaimPruned_DoesNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var abandoned = await svc.AbandonAtDeadlineAsync(_deadline(svc, ctx), CancellationToken.None);

    await Assert.That(abandoned).IsFalse();
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(emitter.Claims.IsHeld(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId))).IsFalse();
  }

  /// <summary>The deadline call checks its argument and its token before it reads anything.</summary>
  [Test]
  public async Task Deadline_NullOrCanceled_ThrowsAsync() {
    var (svc, emitter, _) = _build();

    await Assert.That(async () => await svc.AbandonAtDeadlineAsync(null!, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(async () => await svc.AbandonAtDeadlineAsync(_deadline(svc, new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7())), new CancellationToken(canceled: true)))
      .ThrowsExactly<OperationCanceledException>();
    await Assert.That(emitter.ClaimReads).IsEmpty();
  }

  /// <summary>
  /// A rollback signal that fails during the abandonment is logged, and the abandonment stands: the run is final, and
  /// the watchdog's repair signals it again.
  /// </summary>
  [Test]
  public async Task Abandonment_SignalFails_IsLoggedAndTheAbandonmentStandsAsync() {
    var logger = new SagaCancelTests.CapturingLogger();
    var (svc, emitter, _) = _build(logger: logger);
    emitter.FailPublishing = typeof(SagaRolledBackEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    var abandoned = await svc.AbandonAtDeadlineAsync(_deadline(svc, ctx), CancellationToken.None);

    await Assert.That(abandoned).IsTrue();
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
    await Assert.That(logger.Entries.Any(e => e.Message.Contains("abandon timeframe", StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>
  /// The timeframe registry takes the first declaration of a saga and keeps it, and refuses a blank name or a timeframe
  /// that is not greater than zero.
  /// </summary>
  [Test]
  public async Task Registry_FirstDeclarationStands_AndRefusesANonPositiveTimeframeAsync() {
    var name = $"Registry-{Guid.CreateVersion7():N}";

    SagaAbandonRegistry.Register(name, TimeSpan.FromHours(1));
    SagaAbandonRegistry.Register(name, TimeSpan.FromHours(9));

    await Assert.That(SagaAbandonRegistry.For(name)).IsEqualTo((TimeSpan?)TimeSpan.FromHours(1));
    await Assert.That(SagaAbandonRegistry.For($"Undeclared-{Guid.CreateVersion7():N}")).IsNull();
    await Assert.That(() => SagaAbandonRegistry.Register(name, TimeSpan.Zero)).ThrowsExactly<ArgumentOutOfRangeException>();
    await Assert.That(() => SagaAbandonRegistry.Register(" ", TimeSpan.FromHours(1))).ThrowsExactly<ArgumentException>();
    await Assert.That(() => SagaAbandonRegistry.For(" ")).ThrowsExactly<ArgumentException>();
  }

  /// <summary>
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:AbandonAfter</c> overrides the declared timeframe for that saga only, in
  /// either form a saga declares it; a saga the configuration does not name keeps its declaration.
  /// </summary>
  [Test]
  // AddWhizbangSagas sets the process-wide per-item stream namespace (first registration wins, #2021), so it runs apart
  // from the tests that reset and assert on it (ProcessWideSagaNamespace).
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task ConfiguredAbandonAfter_OverridesTheDeclarationAsync() {
    var generated = $"Generated-{Guid.CreateVersion7():N}";
    var handWritten = $"HandWritten-{Guid.CreateVersion7():N}";
    var untouched = $"Untouched-{Guid.CreateVersion7():N}";
    SagaAbandonRegistry.Register(generated, TimeSpan.FromDays(2));
    SagaAbandonRegistry.Register(untouched, TimeSpan.FromDays(3));
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [$"Whizbang:Sagas:Types:{generated}:AbandonAfter"] = "00:05:00",
      [$"Whizbang:Sagas:Types:{handWritten}:AbandonAfter"] = "00:10:00",
      ["Whizbang:Sagas:Types:SomeOtherSaga:Unrelated"] = "x",
    }).Build());
    services.AddWhizbangSagas();
    services.AddSagaService<StrandedProbe>(handWritten, TimeSpan.FromDays(4));
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(options.AbandonAfterFor(generated)).IsEqualTo((TimeSpan?)TimeSpan.FromMinutes(5));
    await Assert.That(options.AbandonAfterFor(handWritten)).IsEqualTo((TimeSpan?)TimeSpan.FromMinutes(10));
    await Assert.That(options.AbandonAfterFor(untouched)).IsEqualTo((TimeSpan?)TimeSpan.FromDays(3));
    await Assert.That(options.AbandonAfterFor("SomeOtherSaga")).IsNull();
    await Assert.That(() => options.AbandonAfterFor(" ")).ThrowsExactly<ArgumentException>();
  }

  /// <summary>A configured timeframe that is not greater than zero stops the host, naming the key.</summary>
  [Test]
  // AddWhizbangSagas sets the process-wide per-item stream namespace (first registration wins, #2021), so it runs apart
  // from the tests that reset and assert on it (ProcessWideSagaNamespace).
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task ConfiguredAbandonAfter_NotPositive_FailsNamingTheKeyAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Sagas:Types:Zeroed:AbandonAfter"] = "00:00:00",
    }).Build());
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    var thrown = await Assert.That(() => provider.GetRequiredService<SagaOptions>()).ThrowsExactly<ArgumentOutOfRangeException>();
    await Assert.That(thrown!.Message).Contains("Whizbang:Sagas:Types:Zeroed:AbandonAfter");
  }

  /// <summary>
  /// A stall event stored under its former name, from when the stall limit was called abandonment, still loads, as the
  /// renamed type, bare and in its envelope.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  [Test]
  public async Task StalledEvent_StoredUnderTheFormerName_StillLoadsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    const string FORMER = "Whizbang.Sagas.SagaCompletionAbandonedEvent, Whizbang.Sagas";
    var stream = Guid.CreateVersion7();
    var stored = $$"""{"SagaName":"S","StreamId":"{{stream}}","RescheduleCount":4}""";

    var bare = JsonContextRegistry.GetTypeInfoByName(FORMER, options);
    var envelope = JsonContextRegistry.GetTypeInfoByName($"Whizbang.Core.Observability.MessageEnvelope`1[[{FORMER}]], Whizbang.Core", options);
    var loaded = (SagaCompletionStalledEvent)JsonSerializer.Deserialize(stored, bare!)!;

    await Assert.That(bare!.Type).IsEqualTo(typeof(SagaCompletionStalledEvent));
    await Assert.That(envelope!.Type).IsEqualTo(typeof(MessageEnvelope<SagaCompletionStalledEvent>));
    await Assert.That((loaded.SagaName, loaded.StreamId, loaded.RescheduleCount)).IsEqualTo(("S", stream, 4));
  }

  /// <summary>The abandonment and the deadline cross the outbox and the transport through the framework's own JSON context.</summary>
  [Test]
  public async Task AbandonmentEvents_RoundTripThroughTheFrameworkContextAsync() {
    var abandoned = new SagaAbandonedEvent {
      SagaName = "S",
      EntityId = Guid.CreateVersion7(),
      StreamId = Guid.CreateVersion7(),
      AbandonAfter = _twoDays,
      InitiatedAt = _start,
      AbandonedAt = _start + _twoDays,
    };
    var deadline = new SagaAbandonDeadlineEvent { SagaName = "S", EntityId = Guid.CreateVersion7(), StreamId = Guid.CreateVersion7(), AbandonAfter = _twoDays, InitiatedAt = _start };

    var a = JsonSerializer.Deserialize(JsonSerializer.Serialize(abandoned, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaAbandonedEvent>()), Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaAbandonedEvent>())!;
    var d = JsonSerializer.Deserialize(JsonSerializer.Serialize(deadline, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaAbandonDeadlineEvent>()), Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaAbandonDeadlineEvent>())!;

    await Assert.That((a.SagaName, a.EntityId, a.StreamId, a.AbandonAfter, a.InitiatedAt, a.AbandonedAt))
      .IsEqualTo((abandoned.SagaName, abandoned.EntityId, abandoned.StreamId, abandoned.AbandonAfter, abandoned.InitiatedAt, abandoned.AbandonedAt));
    await Assert.That((d.SagaName, d.EntityId, d.StreamId, d.AbandonAfter, d.InitiatedAt))
      .IsEqualTo((deadline.SagaName, deadline.EntityId, deadline.StreamId, deadline.AbandonAfter, deadline.InitiatedAt));
  }

  // ── Fixture ─────────────────────────────────────────────────────────────

  private static SagaAbandonDeadlineEvent _deadline(ClosingSagaService svc, SagaContext ctx) => new() {
    SagaName = svc.Name,
    StreamId = ctx.SagaId,
    EntityId = ctx.EntityId,
    AbandonAfter = _twoDays,
    InitiatedAt = _start,
  };

  private static (MeterListener Listener, List<(long Value, string? Saga)> Counted) _listen(PassiveCounter<long> counter) {
    var counted = new List<(long, string?)>();
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, counter.Instrument)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "saga_name") {
          counted.Add((value, tag.Value as string));
        }
      }
    });
    listener.Start();
    return (listener, counted);
  }

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(
      BaseSagaModel? projection = null, SagaMetrics? metrics = null, Microsoft.Extensions.Logging.ILogger? logger = null, bool declare = true) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock, Metrics = metrics };
    var name = $"Abandon-{Guid.CreateVersion7():N}";
    if (declare) {
      options.DeclareAbandonAfter(name, _twoDays);
    }
    return (new ClosingSagaService(name, emitter, null, projection, options, logger), emitter, clock);
  }

  /// <summary>A hand-written saga service a host registers; nothing here runs it.</summary>
  private sealed class StrandedProbe : ISagaWatchdogParticipant, ISagaRunStreamOwner {
    // A participant with no runs of its own: there is no run stream to register.
    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) { }

    public string SagaName => "StrandedProbe";
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
  }
}
