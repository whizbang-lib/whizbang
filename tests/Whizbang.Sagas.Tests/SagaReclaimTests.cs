// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Generated;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Repositories;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A closed run's progress is reclaimed only once its bookkeeping proves it closed for the grace (#2695, decisions 7 and
/// 15 of the closing-the-books design). The service schedules the trigger when the books close and, when it arrives,
/// hands each batch to the driver's reclaim, which decides; this side only follows the answer. The decision itself is
/// tested against a real database in the EF Core and Dapper driver projects (<c>ClosedRunReclaimTests</c>).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.Reclaim.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaOptions.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaReclaimTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
  private static readonly string _closingType = TypeNameFormatter.Format(typeof(SagaClosedEvent));

  /// <summary>
  /// Closing the books schedules the reclaim trigger for the close plus the grace, after the closing event, and only the
  /// instance that closed the books does.
  /// </summary>
  [Test]
  public async Task Close_SchedulesTheReclaimForTheEndOfTheGraceAsync() {
    var (svc, emitter, _) = _build(configure: o => o.ClosedRunReclaimGrace = TimeSpan.FromDays(3));
    var ctx = _ctx();

    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    var due = emitter.Published.OfType<SagaReclaimDueEvent>().Single();
    await Assert.That(emitter.Published[^1]).IsSameReferenceAs(due).Because("stored after the closing event, so the truncate keeps it");
    await Assert.That((due.SagaName, due.StreamId, due.EntityId, due.ClosedAt, due.Attempt)).IsEqualTo((svc.Name, ctx.SagaId, ctx.EntityId, _start, 0));
    await Assert.That(emitter.Scheduled[due]).IsEqualTo(_start + TimeSpan.FromDays(3));
  }

  /// <summary>
  /// The trigger the instance that closed the books schedules is armed under the run's reclaim claim, so the
  /// stranded-saga sweep, which arms one for a closed run that has none, leaves this run alone (#2744).
  /// </summary>
  [Test]
  public async Task Close_ArmsTheReclaimUnderTheRunsReclaimClaimAsync() {
    var (svc, emitter, _) = _build();
    var ctx = _ctx();

    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaReclaimDueEvent>()).Count().IsEqualTo(1);
    await Assert.That(emitter.Claims.IsHeld(SagaReclaimGuard.ClaimKey(svc.Name, ctx.SagaId))).IsTrue();
  }

  /// <summary>
  /// An instance that loses the closed claim to another instance between its check and its publish schedules nothing:
  /// the instance that closed the books schedules the reclaim.
  /// </summary>
  [Test]
  public async Task Close_LostToAnotherInstance_SchedulesNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = _ctx();
    var closedKey = SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId);
    emitter.BeforeClaimAsync = async key => {
      if (key == closedKey) {
        await emitter.Claims.TryClaimAsync(key, Guid.CreateVersion7(), CancellationToken.None);
      }
    };

    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty().Because("the other instance closed the books");
    await Assert.That(emitter.Published.OfType<SagaReclaimDueEvent>()).IsEmpty();
  }

  /// <summary>A saga that keeps its progress schedules nothing when its run closes.</summary>
  [Test]
  public async Task Reclaim_Keep_SchedulesNothingAsync() {
    var (svc, emitter, _) = _build(perSaga: (o, name) => o.ConfigureProgressDisposition(name, SagaProgressDisposition.Keep));

    await svc.CompleteSagaAsync(_ctx(), SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).Count().IsEqualTo(1);
    await Assert.That(emitter.Published.OfType<SagaReclaimDueEvent>()).IsEmpty();
  }

  /// <summary>
  /// A trigger that arrives before the bookkeeping allows it (the host's clock ran ahead, or the schedule was tampered
  /// with) reclaims nothing and is published again for the moment the database says the grace ends.
  /// </summary>
  [Test]
  public async Task Reclaim_EarlyCommand_IsNotEligibleAndRescheduledAsync() {
    var (svc, emitter, _) = _build();
    var eligibleAt = _start.AddDays(7).AddMinutes(3);
    emitter.Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.NotEligible, eligibleAt, 0, 0);
    var due = _due(svc);

    var outcome = await svc.ReclaimClosedRunAsync(due, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SagaReclaimOutcome.NotYetEligible);
    var again = emitter.Published.OfType<SagaReclaimDueEvent>().Single();
    await Assert.That(emitter.Scheduled[again]).IsEqualTo(eligibleAt).Because("the bookkeeping, not the trigger, says when");
    await Assert.That((again.StreamId, again.EntityId, again.ClosedAt, again.Attempt)).IsEqualTo((due.StreamId, due.EntityId, due.ClosedAt, 1));
    var request = emitter.ReclaimRequests.Single();
    await Assert.That(request.ClosedClaimKey).IsEqualTo(SagaClosedGuard.ClaimKey(svc.Name, due.StreamId));
    await Assert.That(request.Grace).IsEqualTo(TimeSpan.FromDays(7)).Because("the grace defaults to seven days");
  }

  /// <summary>
  /// Topology A: the item streams go in batches of <see cref="SagaOptions.ReclaimBatchSize"/>, derived from the
  /// repository's items, and only the last batch carries the saga stream and the closing event's stored type.
  /// </summary>
  [Test]
  public async Task Reclaim_PerItemStreams_GoesInBatches_TheLastCarryingTheSagaStreamAsync() {
    var items = new SagaClosingTests.ListedItems([.. Enumerable.Range(1, 5).Select(i => new SagaItemModel { ItemIdentifier = $"i{i}" })]);
    var (svc, emitter, _) = _build(items, configure: o => o.ReclaimBatchSize = 2);
    emitter.Reclaimer = r => new ClosedRunReclaimResult(ClosedRunReclaimStatus.Reclaimed, _start, r.ItemStreamIds.Count, r.RunStreamId is null ? 0 : 4);
    var due = _due(svc);

    var outcome = await svc.ReclaimClosedRunAsync(due, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SagaReclaimOutcome.Reclaimed);
    var requests = emitter.ReclaimRequests;
    await Assert.That(requests.Select(r => r.ItemStreamIds.Count)).IsEquivalentTo([2, 2, 1]);
    await Assert.That(requests.Select(r => r.BatchIndex)).IsEquivalentTo([0, 1, 2]);
    await Assert.That(requests.Select(r => r.RunStreamId)).IsEquivalentTo([null, null, (Guid?)due.StreamId]);
    await Assert.That(requests.Select(r => r.ClosingEventType)).IsEquivalentTo([null, null, _closingType]);
    var deriver = new SagaItemStreamIdDeriver(new SagaOptions());
    await Assert.That(requests.SelectMany(r => r.ItemStreamIds))
      .IsEquivalentTo(Enumerable.Range(1, 5).Select(i => deriver.StreamIdOf(due.StreamId, $"i{i}")));
    await Assert.That(requests.All(r => r.Disposition == ClosedRunDisposition.Delete)).IsTrue();
    await Assert.That(emitter.Published).IsEmpty().Because("a reclaimed run schedules nothing more");
  }

  /// <summary>Topology B: a generated saga (no item repository) is one call, carrying only the saga stream.</summary>
  [Test]
  public async Task Reclaim_GeneratedSaga_IsOneCallCarryingTheSagaStreamAsync() {
    var (svc, emitter, _) = _build();
    emitter.Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.Reclaimed, _start, 0, 12);
    var due = _due(svc);

    await Assert.That(await svc.ReclaimClosedRunAsync(due, CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.Reclaimed);

    var request = emitter.ReclaimRequests.Single();
    await Assert.That(request.ItemStreamIds).IsEmpty();
    await Assert.That((request.RunStreamId, request.ClosingEventType, request.BatchIndex)).IsEqualTo(((Guid?)due.StreamId, _closingType, 0));
  }

  /// <summary>
  /// A guard of the removal defers the reclaim (here unprocessed work in the first batch): the remaining batches are not
  /// tried, and the trigger is published again after the retry backoff.
  /// </summary>
  [Test]
  [Arguments(ClosedRunReclaimStatus.Blocked)]
  [Arguments(ClosedRunReclaimStatus.Held)]
  [Arguments(ClosedRunReclaimStatus.CursorBehind)]
  [Arguments(ClosedRunReclaimStatus.AwaitingSeal)]
  [Arguments(ClosedRunReclaimStatus.DebugSkipped)]
  [Arguments(ClosedRunReclaimStatus.Unrecognized)]
  public async Task Reclaim_Deferred_IsPublishedAgainAfterTheBackoffAndStopsAsync(ClosedRunReclaimStatus status) {
    var items = new SagaClosingTests.ListedItems(new SagaItemModel { ItemIdentifier = "a" }, new SagaItemModel { ItemIdentifier = "b" });
    var (svc, emitter, _) = _build(items, configure: o => {
      o.ReclaimBatchSize = 1;
      o.ReclaimRetryBackoff = TimeSpan.FromMinutes(5);
    });
    emitter.Reclaimer = _ => new ClosedRunReclaimResult(status, _start, 0, 0);

    var outcome = await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SagaReclaimOutcome.Deferred);
    await Assert.That(emitter.ReclaimRequests).Count().IsEqualTo(1).Because("a deferred batch stops the run's reclaim until the retry");
    var again = emitter.Published.OfType<SagaReclaimDueEvent>().Single();
    await Assert.That(emitter.Scheduled[again]).IsEqualTo(_start + TimeSpan.FromMinutes(5));
  }

  /// <summary>A run with no closed claim, or a saga stream with no closing event, is left alone: nothing more is scheduled.</summary>
  [Test]
  public async Task Reclaim_NotClosedOrNoClosingEvent_StopsAndSchedulesNothingAsync() {
    var (svc, emitter, _) = _build();
    emitter.Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.NotEligible, null, 0, 0);
    await Assert.That(await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.NotClosed);

    emitter.Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.NoClosingEvent, _start, 0, 0);
    await Assert.That(await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.NoClosingEvent);

    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>A host with no closed-run reclaimer (no Postgres driver) reclaims nothing and schedules nothing more.</summary>
  [Test]
  public async Task Reclaim_WithNoReclaimerRegistered_StopsAndSchedulesNothingAsync() {
    var (svc, emitter, _) = _build();

    await Assert.That(await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.Unsupported);
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// The default emitter bridge, for an emitter that implements none (the interface's own default), answers that no
  /// reclaimer is registered.
  /// </summary>
  [Test]
  public async Task Emitter_WithoutAReclaimBridge_AnswersNullAsync() {
    ISagaEventEmitter emitter = new PublishOnlyEmitter();

    await Assert.That(await emitter.ReclaimClosedRunAsync(new ClosedRunReclaimRequest { ClosedClaimKey = "k", Grace = TimeSpan.Zero }, CancellationToken.None)).IsNull();
  }

  /// <summary>A saga switched to Keep after its trigger was scheduled reclaims nothing when the trigger arrives.</summary>
  [Test]
  public async Task Reclaim_KeptSinceItWasScheduled_ReclaimsNothingAsync() {
    var (svc, emitter, _) = _build(perSaga: (o, name) => o.ConfigureProgressDisposition(name, SagaProgressDisposition.Keep));
    emitter.Reclaimer = _ => throw new InvalidOperationException("a kept run is never handed to the reclaimer");

    await Assert.That(await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None)).IsEqualTo(SagaReclaimOutcome.Kept);
    await Assert.That(emitter.ReclaimRequests).IsEmpty();
  }

  /// <summary>A saga whose disposition is Archive asks the reclaimer to archive, with its own grace.</summary>
  [Test]
  public async Task Reclaim_Archive_AsksTheReclaimerToArchiveAsync() {
    var (svc, emitter, _) = _build(perSaga: (o, name) => {
      o.ConfigureProgressDisposition(name, SagaProgressDisposition.Archive);
      o.ConfigureReclaimGrace(name, TimeSpan.FromDays(30));
    });
    emitter.Reclaimer = _ => new ClosedRunReclaimResult(ClosedRunReclaimStatus.Reclaimed, _start, 0, 3);

    await svc.ReclaimClosedRunAsync(_due(svc), CancellationToken.None);

    var request = emitter.ReclaimRequests.Single();
    await Assert.That(request.Disposition).IsEqualTo(ClosedRunDisposition.Archive);
    await Assert.That(request.Grace).IsEqualTo(TimeSpan.FromDays(30));
  }

  /// <summary>A null trigger is refused before anything is read.</summary>
  [Test]
  public async Task Reclaim_NullTrigger_ThrowsAsync() {
    var (svc, _, _) = _build();

    await Assert.That(async () => await svc.ReclaimClosedRunAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Configuration wins over the declaration: a saga's configured disposition over what its <c>[Saga]</c> registered, and
  /// its configured grace over the global one. A negative grace is refused, naming the key.
  /// </summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task Configuration_PerSagaGraceAndDisposition_WinOverTheDeclarationAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Sagas:ClosedRunReclaimGrace"] = "2.00:00:00",
      ["Whizbang:Sagas:ReclaimBatchSize"] = "250",
      ["Whizbang:Sagas:ClosedRunReclaimMaxDuration"] = "08:00:00",
      ["Whizbang:Sagas:Types:GeneratorTestArchived:ProgressDisposition"] = "Delete",
      ["Whizbang:Sagas:Types:GeneratorTestArchived:ReclaimGrace"] = "14.00:00:00",
    }).Build());
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddSingleton<IOptions<MaintenanceWorkerOptions>>(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = 42 }));
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(SagaProgressRegistry.For("GeneratorTestArchived")).IsEqualTo((SagaProgressDisposition?)SagaProgressDisposition.Archive);
    await Assert.That(options.ProgressDispositionFor("GeneratorTestArchived")).IsEqualTo(SagaProgressDisposition.Delete);
    await Assert.That(options.ProgressDispositionFor("GeneratorTestKept")).IsEqualTo(SagaProgressDisposition.Keep);
    await Assert.That(options.ProgressDispositionFor("NeverDeclared")).IsEqualTo(SagaProgressDisposition.Delete);
    await Assert.That(options.ReclaimGraceFor("GeneratorTestArchived")).IsEqualTo(TimeSpan.FromDays(14));
    await Assert.That(options.ReclaimGraceFor("NeverDeclared")).IsEqualTo(TimeSpan.FromDays(2));
    await Assert.That(options.ReclaimBatchSize).IsEqualTo(250);
    await Assert.That(options.ClosedRunReclaimMaxDuration).IsEqualTo(TimeSpan.FromHours(8));
    await Assert.That(options.ReclaimRetryBackoff).IsEqualTo(TimeSpan.FromSeconds(42))
      .Because("a deferred reclaim retries on the maintenance worker's destruction backoff");
    await Assert.That(() => options.ConfigureReclaimGrace("X", TimeSpan.FromSeconds(-1)))
      .Throws<ArgumentOutOfRangeException>().WithMessageContaining("Whizbang:Sagas:Types:X:ReclaimGrace");
  }

  /// <summary>
  /// #3427: the longest one reclaim may run is four hours unless a host says otherwise, and it cannot be zero, negative
  /// or off. The refusal names the configuration key.
  /// </summary>
  [Test]
  [Arguments(0L)]
  [Arguments(-1L)]
  public async Task Options_ClosedRunReclaimMaxDuration_DefaultsToFourHours_AndMustBePositiveAsync(long ticks) {
    var options = new SagaOptions();

    await Assert.That(options.ClosedRunReclaimMaxDuration).IsEqualTo(TimeSpan.FromHours(4));
    await Assert.That(() => options.ClosedRunReclaimMaxDuration = TimeSpan.FromTicks(ticks))
      .Throws<ArgumentOutOfRangeException>().WithMessageContaining("Whizbang:Sagas:ClosedRunReclaimMaxDuration");
    await Assert.That(options.ClosedRunReclaimMaxDuration).IsEqualTo(TimeSpan.FromHours(4)).Because("a refused value changes nothing");
  }

  /// <summary>#3427: a configured maximum that is not positive stops the host when its saga options are first read, naming the key.</summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task Configuration_ClosedRunReclaimMaxDurationOfZero_IsRefusedNamingItsKeyAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Sagas:ClosedRunReclaimMaxDuration"] = "00:00:00",
    }).Build());
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(() => provider.GetRequiredService<SagaOptions>())
      .Throws<ArgumentOutOfRangeException>().WithMessageContaining("Whizbang:Sagas:ClosedRunReclaimMaxDuration");
  }

  /// <summary>The reclaim settings refuse values that make no sense, and blank saga names are refused.</summary>
  [Test]
  public async Task Options_ReclaimSettings_RefuseValuesOutOfRangeAsync() {
    var options = new SagaOptions();

    await Assert.That(options.ClosedRunReclaimGrace).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(options.ReclaimBatchSize).IsEqualTo(100);
    await Assert.That(() => options.ClosedRunReclaimGrace = TimeSpan.FromTicks(-1)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => options.ReclaimBatchSize = 0).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => options.ReclaimGraceFor(" ")).Throws<ArgumentException>();
    await Assert.That(() => options.ProgressDispositionFor("")).Throws<ArgumentException>();
    options.ClosedRunReclaimGrace = TimeSpan.Zero;
    await Assert.That(options.ClosedRunReclaimGrace).IsEqualTo(TimeSpan.Zero).Because("no grace at all is allowed");
  }

  /// <summary>The first declaration of a saga's disposition stands; an undeclared saga has none; a blank name is refused.</summary>
  [Test]
  public async Task Registry_FirstDeclarationStands_AndAnUndeclaredSagaHasNoneAsync() {
    var name = $"Registry-{Guid.CreateVersion7():N}";

    SagaProgressRegistry.Register(name, SagaProgressDisposition.Archive);
    SagaProgressRegistry.Register(name, SagaProgressDisposition.Keep);

    await Assert.That(SagaProgressRegistry.For(name)).IsEqualTo((SagaProgressDisposition?)SagaProgressDisposition.Archive);
    await Assert.That(SagaProgressRegistry.For(name + "-other")).IsNull();
    await Assert.That(() => SagaProgressRegistry.Register(" ", SagaProgressDisposition.Keep)).Throws<ArgumentException>();
    await Assert.That(() => SagaProgressRegistry.For("")).Throws<ArgumentException>();
  }

  /// <summary>The trigger crosses the outbox, the transport and the inbox through the framework's context, by its pinned name.</summary>
  [Test]
  public async Task ReclaimDueEvent_RoundTripsThroughTheFrameworkContextAsync() {
    var due = new SagaReclaimDueEvent { SagaName = "S", EntityId = Guid.CreateVersion7(), StreamId = Guid.CreateVersion7(), ClosedAt = _start, Attempt = 2 };

    var json = JsonSerializer.Serialize(due, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaReclaimDueEvent>());
    var back = JsonSerializer.Deserialize(json, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaReclaimDueEvent>())!;

    await Assert.That((back.SagaName, back.EntityId, back.StreamId, back.ClosedAt, back.Attempt))
      .IsEqualTo((due.SagaName, due.EntityId, due.StreamId, due.ClosedAt, due.Attempt));
    await Assert.That(new SagaFrameworkEventStreamIds().ExtractStreamId(due, typeof(SagaReclaimDueEvent))).IsEqualTo((Guid?)due.StreamId);
    var moved = Guid.CreateVersion7();
    await Assert.That(new SagaFrameworkEventStreamIds().SetStreamId(due, moved)).IsTrue();
    await Assert.That(due.StreamId).IsEqualTo(moved);
  }

  // -------------------------------------------------------------------------------------------

  private static SagaContext _ctx() => new(Guid.CreateVersion7(), Guid.CreateVersion7());

  private static SagaReclaimDueEvent _due(ClosingSagaService svc) =>
    new() { SagaName = svc.Name, StreamId = Guid.CreateVersion7(), EntityId = Guid.CreateVersion7(), ClosedAt = _start.AddDays(-7) };

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(
      ISagaItemRepository? itemRepository = null, Action<SagaOptions>? configure = null, Action<SagaOptions, string>? perSaga = null) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    configure?.Invoke(options);
    var name = $"Reclaim-{Guid.CreateVersion7():N}";
    perSaga?.Invoke(options, name);
    return (new ClosingSagaService(name, emitter, itemRepository, projection: null, options, logger: null), emitter, clock);
  }

  /// <summary>An emitter that implements only what the interface requires, so every other member is the interface's default.</summary>
  private sealed class PublishOnlyEmitter : ISagaEventEmitter {
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent => Task.CompletedTask;

    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent
      => Task.FromResult(true);
  }
}
