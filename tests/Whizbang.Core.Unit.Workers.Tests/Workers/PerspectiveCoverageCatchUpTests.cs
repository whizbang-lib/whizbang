// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3294: the bulk catch-up of one perspective's coverage gaps, as the rebuild queue runs it. It walks the store's gaps in
/// batches of the configured size and rebuilds the perspective's gap streams of each batch as one rebuild of selected
/// streams, each batch admitted as heavy work; a busy server ends it early, cancellation stops it, and a host with no walk
/// or no rebuild handling fails it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveCoverageCatchUp.cs</code-under-test>
public class PerspectiveCoverageCatchUpTests {
  private const string ORDERS = "OrdersPerspective";
  private const string ITEMS = "ItemsPerspective";

  [Test]
  public async Task ACatchUp_RebuildsThePerspectivesGapStreams_InBatchesOfTheConfiguredSize_UntilTheWalkEndsAsync() {
    // Ten gaps, seven of them the perspective's, walked four at a time: pages of 4, 4 and 2, each holding some of them.
    var gaps = Enumerable.Range(1, 10).Select(i => _at(i, i % 3 == 0 ? ITEMS : ORDERS)).ToList();
    var coordinator = new PagingCoordinator(gaps);
    var handler = new CaptureHandler();
    var measured = new List<long>();
    using var metrics = _metrics(measured);
    var options = new StreamIntegrityOptions {
      CoverageCatchUpBatchStreams = 4,
      MaxCoverageWalkStreamsPerQuery = 9,
      AuditSettleWindowMinutes = 30,
    };
    await using var services = _services(coordinator, handler, options: options, metrics: metrics.Metrics, withLogging: true);
    var origin = new RebuildOrigin(TrackedGuid.New(), RebuildTrigger.Requested, "integrity-audit") {
      ArchivedData = RebuildArchivedData.IncludeWhileLive,
    };

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, origin, CancellationToken.None);

    var expected = coordinator.Ordered.Where(g => g.PerspectiveName == ORDERS).Select(g => g.StreamId).ToList();
    await Assert.That(handler.Requests.SelectMany(r => r.IncludeStreamIds!).ToList()).IsEquivalentTo(expected,
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("every gap stream of the perspective is rebuilt once, in the walk's order");
    await Assert.That(handler.Requests.Count).IsEqualTo(3).Because("one rebuild per batch of the walk");
    await Assert.That(handler.Requests.All(r => r.IncludeStreamIds!.Length <= 4)).IsTrue()
      .Because("no batch names more streams than the configured batch");
    await Assert.That(handler.Requests.All(r => r.Mode == RebuildMode.SelectedStreams
      && r.PerspectiveNames!.SequenceEqual([ORDERS]) && r.RequestedBy == "integrity-audit"
      && r.ArchivedData == RebuildArchivedData.IncludeWhileLive && r.RequestId is not null)).IsTrue()
      .Because("each batch is its own recorded rebuild, asked for by whoever asked for the catch-up, reading what it may of the archive");
    await Assert.That(coordinator.Asked).IsEquivalentTo([(4, 9, TimeSpan.FromMinutes(30))]).Because("the walk is asked with the configured batch, page and settle window");
    await Assert.That(coordinator.AskedAfter.Count).IsEqualTo(3);
    await Assert.That(coordinator.AskedAfter[0]).IsNull();
    await Assert.That(coordinator.AskedAfter[1]).IsEqualTo(coordinator.Ordered[3]).Because("each batch resumes after the last gap of the one before");
    await Assert.That((result.Success, result.StreamsProcessed, result.StreamsRequested, result.PerspectiveName)).IsEqualTo((true, 7, 7, ORDERS));
    metrics.Listener.RecordObservableInstruments();
    await Assert.That(measured.Sum()).IsEqualTo(7L).Because("the streams handed to the batches are counted per perspective");
  }

  [Test]
  public async Task APageWithNoneOfThePerspectivesGaps_RebuildsNothing_AndTheWalkGoesOnAsync() {
    // The first page (two gaps) holds only the other perspective's; the second holds the one gap of this one.
    var coordinator = new PagingCoordinator([_at(1, ITEMS), _at(2, ITEMS), _at(3, ORDERS)]);
    var handler = new CaptureHandler();
    await using var services = _services(coordinator, handler, options: new StreamIntegrityOptions { CoverageCatchUpBatchStreams = 2 });

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(TrackedGuid.New()), CancellationToken.None);

    await Assert.That(handler.Requests.Count).IsEqualTo(1).Because("a page holding none of the perspective's gaps asks for no rebuild");
    await Assert.That(result.StreamsProcessed).IsEqualTo(1);
  }

  [Test]
  public async Task ABusyServer_EndsTheCatchUpEarly_WithWhatItRebuiltAsync() {
    var coordinator = new PagingCoordinator([.. Enumerable.Range(0, 6).Select(_ => _gap(ORDERS))]);
    var handler = new CaptureHandler();
    var admission = new OnceAdmission();
    await using var services = _services(coordinator, handler, options: new StreamIntegrityOptions { CoverageCatchUpBatchStreams = 2 },
      admission: admission, clock: new FakeTimeProvider());

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(TrackedGuid.New()), CancellationToken.None);

    await Assert.That(handler.Requests.Count).IsEqualTo(1)
      .Because("each batch is admitted as heavy work, and a busy server is never made to take the rest");
    await Assert.That(admission.Asked).IsEquivalentTo([PerspectiveCoverageCatchUp.HEAVY_WORK_KIND, PerspectiveCoverageCatchUp.HEAVY_WORK_KIND]);
    await Assert.That(admission.Released).IsEqualTo(1).Because("the lease is held only for its batch");
    await Assert.That((result.Success, result.StreamsProcessed)).IsEqualTo((true, 2));
    await Assert.That(coordinator.AskedAfter.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ACanceledCatchUp_Stops_AsARebuildDoesAsync() {
    var coordinator = new PagingCoordinator([.. Enumerable.Range(0, 6).Select(_ => _gap(ORDERS))]);
    using var cancel = new CancellationTokenSource();
    var handler = new CaptureHandler { OnRequest = cancel.Cancel };
    await using var services = _services(coordinator, handler, options: new StreamIntegrityOptions { CoverageCatchUpBatchStreams = 2 });

    await Assert.That(async () => await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(), cancel.Token))
      .Throws<OperationCanceledException>().Because("the rebuild queue hands a canceled operation back, and the next start runs it again");
    await Assert.That(handler.Requests.Count).IsEqualTo(1);
  }

  [Test]
  public async Task WithoutOptions_TheDefaultsApplyAsync() {
    var coordinator = new PagingCoordinator([_gap(ORDERS)]);
    await using var services = _services(coordinator, new CaptureHandler());

    _ = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(), CancellationToken.None);

    var defaults = new StreamIntegrityOptions();
    await Assert.That(coordinator.Asked).IsEquivalentTo([(defaults.CoverageCatchUpBatchStreams, defaults.MaxCoverageWalkStreamsPerQuery,
      TimeSpan.FromMinutes(defaults.AuditSettleWindowMinutes))]);
    await Assert.That(defaults.CoverageCatchUpBatchStreams).IsEqualTo(RebuildPerspectiveCommand.DEFAULT_STREAMS_PER_COMMAND);
    await Assert.That(defaults.CoverageCatchUpThreshold).IsEqualTo(50);
  }

  [Test]
  public async Task AHostWithoutAWalk_FailsTheCatchUp_SayingWhyAsync() {
    await using var services = new ServiceCollection().AddSingleton<IPerspectiveRebuildRequestHandler>(new CaptureHandler()).BuildServiceProvider();

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(), CancellationToken.None);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error!).Contains("no work coordinator or no rebuild handling");
  }

  [Test]
  public async Task AHostWithoutRebuildHandling_FailsTheCatchUpAsync() {
    await using var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(new PagingCoordinator([])).BuildServiceProvider();

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(), CancellationToken.None);

    await Assert.That(result.Success).IsFalse();
  }

  [Test]
  public async Task ACatchUp_ReachesTheEndOfTheStore_HoweverLongItTakes_WhateverTheAuditsWalkBudgetIsAsync() {
    // #3382: the audit's walk goes on from a position it keeps; a catch-up keeps none, so a budget would send it back to
    // the start of the store each time and it might never reach the end.
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var coordinator = new PagingCoordinator([.. Enumerable.Range(1, 6).Select(i => _at(i, ORDERS))]) {
      OnRead = () => clock.Advance(TimeSpan.FromHours(1)),
    };
    var handler = new CaptureHandler();
    await using var services = _services(coordinator, handler,
      new StreamIntegrityOptions { CoverageCatchUpBatchStreams = 1, CoverageWalkBudgetPerAudit = TimeSpan.FromSeconds(1) }, clock: clock);

    var result = await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, new RebuildOrigin(), CancellationToken.None);

    await Assert.That((result.Success, result.StreamsProcessed)).IsEqualTo((true, 6));
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();
    await Assert.That(async () => await PerspectiveCoverageCatchUp.RunAsync(null!, ORDERS, new RebuildOrigin(), CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await PerspectiveCoverageCatchUp.RunAsync(services, null!, new RebuildOrigin(), CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await PerspectiveCoverageCatchUp.RunAsync(services, ORDERS, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  // A gap on the stream numbered n, so the walk's order is the numbers' order.
  private static PerspectiveCoverageGap _at(int stream, string perspective) =>
    new() { StreamId = Guid.Parse($"00000000-0000-0000-0000-{stream:D12}"), PerspectiveName = perspective, EventCount = 1 };

  private static PerspectiveCoverageGap _gap(string perspective) =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = perspective, EventCount = 1 };

  private static ServiceProvider _services(
      PagingCoordinator coordinator, CaptureHandler handler, StreamIntegrityOptions? options = null,
      StreamIntegrityMetrics? metrics = null, IHeavyWorkAdmission? admission = null, TimeProvider? clock = null,
      bool withLogging = false) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IPerspectiveRebuildRequestHandler>(handler);
    if (options is not null) {
      services.AddSingleton(Options.Create(options));
    }
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    if (admission is not null) {
      services.AddSingleton(admission);
    }
    if (clock is not null) {
      services.AddSingleton(clock);
    }
    if (withLogging) {
      services.AddLogging();
    }
    return services.BuildServiceProvider();
  }

  private static MeteredCatchUp _metrics(List<long> measured) {
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CoverageCatchUpStreams.Meter)
            && instrument.Name == "whizbang.stream_integrity.coverage_catch_up_streams") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => measured.Add(value));
    listener.Start();
    return new MeteredCatchUp(metrics, listener);
  }

  private sealed record MeteredCatchUp(StreamIntegrityMetrics Metrics, MeterListener Listener) : IDisposable {
    public void Dispose() => Listener.Dispose();
  }

  /// <summary>Pages the gaps like the real walk, ordered by stream then perspective.</summary>
  private sealed class PagingCoordinator(IReadOnlyList<PerspectiveCoverageGap> gaps) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<PerspectiveCoverageGap> Ordered { get; } =
      [.. gaps.OrderBy(g => g.StreamId).ThenBy(g => g.PerspectiveName, StringComparer.Ordinal)];
    public List<PerspectiveCoverageGap?> AskedAfter { get; } = [];
    public HashSet<(int Batch, int PerQuery, TimeSpan Settle)> Asked { get; } = [];
    public Action OnRead { get; init; } = static () => { };

    public Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
        TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after, int maxStreamsPerQuery,
        CancellationToken cancellationToken = default) {
      AskedAfter.Add(after);
      OnRead();
      Asked.Add((maxGaps, maxStreamsPerQuery, settleWindow));
      var start = after is null ? 0 : Ordered.IndexOf(after) + 1;
      return Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>([.. Ordered.Skip(start).Take(maxGaps)]);
    }
  }

  private sealed class CaptureHandler : IPerspectiveRebuildRequestHandler {
    public List<RebuildPerspectiveCommand> Requests { get; } = [];
    public Action OnRequest { get; init; } = static () => { };
    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      Requests.Add(message);
      OnRequest();
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Admits the first batch and defers every later one.</summary>
  private sealed class OnceAdmission : IHeavyWorkAdmission {
    public List<string> Asked { get; } = [];
    public int Released { get; private set; }
    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      Asked.Add(kind);
      return Task.FromResult<IAsyncDisposable?>(Asked.Count == 1 ? new Lease(this) : null);
    }
    private sealed class Lease(OnceAdmission owner) : IAsyncDisposable {
      public ValueTask DisposeAsync() {
        owner.Released++;
        return ValueTask.CompletedTask;
      }
    }
  }
}
