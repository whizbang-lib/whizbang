// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2992: a stream-level page the origin sends in several chunks is followed once. Every chunk of one answer carries the
/// same resume cursor, and the walk used to follow it from each chunk: a page in 6 chunks sent 6 identical follow-up asks,
/// each answered in turn, so <see cref="StreamIntegrityOptions.MaxManifestPagesPerAudit"/> was spent on duplicates and an
/// audit reached about 2 distinct pages instead of 8. A chunk whose answer the walk already followed (or stopped at the
/// budget) is compared as before and asks nothing.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  private const int CHUNKS_PER_PAGE = 6;

  private static (AuditCoordinator Coordinator, CaptureTransport Transport, IntegrityManifestReceptor Receptor) _chunkedFixture(
      int maxPages, StreamIntegrityMetrics? metrics = null, TimeProvider? clock = null) {
    var coordinator = new AuditCoordinator();
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    var sp = _provider(coordinator, transport,
      new StreamIntegrityOptions { MaxManifestPagesPerAudit = maxPages, PublishReportEvents = false }, tracker: tracker,
      metrics: metrics, clock: clock);
    tracker.RecordCheckpoint(coordinator.OriginId, "origin-svc", _fixedNow, "origin.requests");
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);
    return (coordinator, transport, receptor);
  }

  // One page of a walk, as the origin sends it: CHUNKS_PER_PAGE chunks of the same answer, each naming its own (matching)
  // streams and all carrying the answer's request id and resume cursor.
  private static async Task _deliverPageInChunksAsync(
      AuditCoordinator coordinator, IntegrityManifestReceptor receptor, Guid? requestId, Guid? cursor) {
    for (var chunk = 0; chunk < CHUNKS_PER_PAGE; chunk++) {
      var stream = TrackedGuid.New().Value;
      coordinator.ReceivedDigests = [.. coordinator.ReceivedDigests, _digest(stream, 41, 42, 5)];
      await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 41, 42, 5)]) with {
        SinceSequence = CURSOR_SINCE,
        ComputedThrough = CURSOR_THROUGH,
        ChunkCount = CHUNKS_PER_PAGE,
        RequestId = requestId,
        ResumeAfterStreamId = cursor,
      });
    }
  }

  [Test]
  public async Task CursorFollow_APageInSixChunks_AsksForTheNextPageOnceAsync() {
    var (coordinator, transport, receptor) = _chunkedFixture(maxPages: 8);
    var cursor = TrackedGuid.New().Value;

    await _deliverPageInChunksAsync(coordinator, receptor, TrackedGuid.New().Value, cursor);

    var asks = _streamAsks(transport);
    await Assert.That(asks.Length).IsEqualTo(1)
      .Because("the chunks are one answer with one cursor; following it from each chunk asks for the same page six times");
    await Assert.That(asks[0].ResumeAfterStreamId).IsEqualTo(cursor);
  }

  [Test]
  public async Task CursorFollow_FromAnOriginThatEchoesNoRequestId_AsksForTheNextPageOnceAsync() {
    // An origin on a release that predates the request id (#2365) sends none; the chunks of its answer still share a cursor.
    var (coordinator, transport, receptor) = _chunkedFixture(maxPages: 8);
    var cursor = TrackedGuid.New().Value;

    await _deliverPageInChunksAsync(coordinator, receptor, requestId: null, cursor);

    var asks = _streamAsks(transport);
    await Assert.That(asks.Length).IsEqualTo(1)
      .Because("a mixed-version fleet's older origin chunks its pages too, and its walk is bounded the same way");
    await Assert.That(asks[0].ResumeAfterStreamId).IsEqualTo(cursor);
  }

  [Test]
  public async Task CursorFollow_AWalkOfChunkedPages_ReachesEightDistinctPagesBeforeTheBudget_AndStopsOnceAsync() {
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var (coordinator, transport, receptor) = _chunkedFixture(maxPages: 8, metrics);
    var cursors = new List<Guid>();

    // Nine pages: each one's follow-up is answered by the next, until the budget stops the walk at the ninth.
    for (var page = 0; page < 9; page++) {
      var cursor = TrackedGuid.New().Value;
      cursors.Add(cursor);
      await _deliverPageInChunksAsync(coordinator, receptor, TrackedGuid.New().Value, cursor);
    }

    var asks = _streamAsks(transport);
    await Assert.That(asks.Select(a => a.ResumeAfterStreamId!.Value)).IsEquivalentTo(cursors.Take(8))
      .Because("the budget counts distinct pages: eight follow-ups reach eight pages, not the first page asked six times and the second twice");
    await Assert.That(_counterTotal(metrics.ManifestPagesCapped.Instrument)).IsEqualTo(1L)
      .Because("the walk stops at the budget once, not once per chunk of the page it stopped at");
    await Assert.That(coordinator.DrillTypeCursors.Values.Distinct()).IsEquivalentTo([cursors[8]])
      .Because("the next audit resumes where this walk stopped");
  }

  [Test]
  public async Task CursorFollow_ALaterWalkReachingTheSameCursor_FollowsItAgainAsync() {
    // The once-per-answer rule is keyed by the answer, not by the cursor alone: a later walk of the same window (a re-check
    // after a repair, another drill-down) that reaches the same stream asks for the page after it again.
    var (coordinator, transport, receptor) = _chunkedFixture(maxPages: 8);
    var cursor = TrackedGuid.New().Value;

    await _deliverPageInChunksAsync(coordinator, receptor, TrackedGuid.New().Value, cursor);
    await _deliverPageInChunksAsync(coordinator, receptor, TrackedGuid.New().Value, cursor);

    await Assert.That(_streamAsks(transport).Select(a => a.ResumeAfterStreamId)).IsEquivalentTo(new Guid?[] { cursor, cursor })
      .Because("each answer is followed once; two answers are two walks");
  }

  [Test]
  public async Task CursorFollow_AWalkIdleForAnAuditInterval_StartsOverWithAFreshBudgetAsync() {
    // The budget bounds one audit's burst of pages; a walk idle for a whole audit interval belongs to an earlier audit, so
    // what it spent, and the answers it handled, do not carry over.
    var clock = new FakeTimeProvider(_fixedNow);
    var (coordinator, transport, receptor) = _chunkedFixture(maxPages: 1, clock: clock);
    var requestId = TrackedGuid.New().Value;
    var cursor = TrackedGuid.New().Value;

    await _deliverPageInChunksAsync(coordinator, receptor, requestId, cursor);
    await _deliverPageInChunksAsync(coordinator, receptor, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await Assert.That(_streamAsks(transport).Length).IsEqualTo(1)
      .Because("the second page is past a budget of one while the walk is in its audit's burst");

    clock.Advance(TimeSpan.FromMinutes(new StreamIntegrityOptions().AuditIntervalMinutes));
    await _deliverPageInChunksAsync(coordinator, receptor, requestId, cursor);

    await Assert.That(_streamAsks(transport).Select(a => a.ResumeAfterStreamId)).IsEquivalentTo(new Guid?[] { cursor, cursor })
      .Because("an audit interval later the walk starts over: its budget is fresh and the answer it handled is forgotten");
  }

  private static long _counterTotal(Instrument instrument) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (published, l) => {
        if (ReferenceEquals(published, instrument)) {
          l.EnableMeasurementEvents(published);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => total += value);
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }
}
