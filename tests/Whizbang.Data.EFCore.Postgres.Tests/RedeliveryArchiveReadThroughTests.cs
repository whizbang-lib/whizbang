// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Unit tests (no Postgres) of #2970 on the answering side: <see cref="RedeliveryRequestReceptor"/> reads the origin's
/// archive through (<see cref="IArchivedRedeliverySource"/>) for the events it wrote and archived. An ordinary answer
/// ships the archived part of its selection before the live part; a window merges the two in commit order. Both stay
/// within the request's bound and the answer's archive budget, say what they left, and never ship an event whose archive
/// object could not be read.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
[NotInParallel("RedeliveryBuildGate")]   // the receptor's per-process build gate is shared state
[Category("Shard1")]
public class RedeliveryArchiveReadThroughTests {
  private const string TYPE = "Contracts.ProbeHappened";
  private static readonly Guid _s1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private static readonly Guid _s2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
  private static readonly Guid _s3 = Guid.Parse("33333333-3333-3333-3333-333333333333");

  // ── the ordinary answer ───────────────────────────────────────────────────────────────

  [Test]
  public async Task Ordinary_ShipsTheArchivedEventsItWrote_BeforeItsLiveOnes_WithTheirPositionsAndVersionsAsync() {
    var archive = new FakeArchive();
    var a1 = archive.Hold(_s1, version: 1, seq: 11, firstVersion: 1);
    var a2 = archive.Hold(_s1, version: 2, seq: 12, firstVersion: 1);
    var live = _evt(_s1, version: 3, seq: 20);
    var coordinator = new FakeCoordinator { Events = [live] };
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive);

    await _receptor(sp).HandleAsync(_request(streams: [_s1], from: 10, to: 99));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([a1, a2, live.EventId])
      .Because("the archived history goes first, in version order, then what the origin still holds live");
    var archived = serializer.Composites[0];
    await Assert.That(archived.InnerCommitSequences).IsEquivalentTo([(long?)11, 12])
      .Because("each archived event carries the origin position the archive recorded for it, as a live redelivery would");
    await Assert.That(archived.InnerStreamVersions).IsEquivalentTo([(long?)1, 2])
      .Because("and the stream version it was appended at here (#2932)");
    await Assert.That(archived.AnsweredFromCommitSequence).IsEqualTo(10L);
    await Assert.That(archived.AnsweredToCommitSequence).IsEqualTo(99L);
    await Assert.That(archive.Selections[0].AuthoredBy).IsEqualTo("orders-svc")
      .Because("only events this service wrote are read through, as on the live path (#2032)");
    await Assert.That(archive.Selections[0].StreamIds).IsEquivalentTo([_s1]);
    await Assert.That(serializer.Composites[^1].AnsweredPartialStreamIds).IsEquivalentTo([_s1])
      .Because("the stream's archived part rode another bundle, so the live bundle carries it only in part");
  }

  [Test]
  public async Task Ordinary_WithTheReadThroughOff_NeverAsksTheArchive_AndAnswersFromTheLiveStoreAsBeforeAsync() {
    var archive = new FakeArchive();
    _ = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    var live = _evt(_s1, version: 2, seq: 2);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator { Events = [live] }, serializer, archive,
      new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 0 });

    await _receptor(sp).HandleAsync(_request(streams: [_s1]));

    await Assert.That(archive.Selections).IsEmpty().Because("0 objects turns the read-through off");
    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([live.EventId]);
    await Assert.That(serializer.Composites[0].AnsweredPartialStreamIds).IsNull();
  }

  [Test]
  public async Task Ordinary_AtTheArchiveBudget_ShipsWhatItRead_LeavesTheRest_AndSaysSoAsync() {
    var archive = new FakeArchive();
    var e1 = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1, objectBytes: 10);
    var e2 = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1, objectBytes: 10);
    _ = archive.Hold(_s3, version: 1, seq: 3, firstVersion: 1, objectBytes: 10);
    var serializer = new CaptureSerializer();
    var metrics = _metrics(out var meters);
    await using var ownedMeters = meters;
    using var capped = new MetricProbe(metrics.RedeliveryAnswersCapped.Instrument, "kind");
    await using var sp = _provider(new FakeCoordinator(), serializer, archive,
      new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 2 }, metrics);

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([e1, e2])
      .Because("the answer reads two archive objects and no more; the third is left for the next ask");
    await Assert.That(archive.ObjectsRead).IsEqualTo(2);
    await Assert.That(capped.Total(StreamIntegrityMetrics.CAPPED_ARCHIVE_BUDGET)).IsEqualTo(1L)
      .Because("an answer that stopped at its archive budget is counted once");
  }

  // ── #2977: an answer that left something behind says so, once, at its end ───────────────

  /// <summary>What an answer can leave behind.</summary>
  public enum LeftBehind {
    /// <summary>Everything asked for was carried.</summary>
    Nothing,
    /// <summary>An object past the archive read budget.</summary>
    PastTheArchiveBudget,
    /// <summary>An object that cannot be read.</summary>
    Unreadable,
    /// <summary>An archived event past the answer's event cap.</summary>
    ArchivedPastTheCap,
    /// <summary>A live event past the answer's event cap.</summary>
    LivePastTheCap,
    /// <summary>An object whose positions are not yet recorded.</summary>
    AwaitingPositions,
    /// <summary>An object of a stream the request did not name whose positions are not yet recorded.</summary>
    AwaitingPositionsSomewhere,
    /// <summary>An event over the transport's message size limit, with no body store to offload it to.</summary>
    TooLargeToSend,
  }

  [Test]
  [Arguments(LeftBehind.Nothing, false)]
  [Arguments(LeftBehind.PastTheArchiveBudget, true)]
  [Arguments(LeftBehind.Unreadable, true)]
  [Arguments(LeftBehind.ArchivedPastTheCap, true)]
  [Arguments(LeftBehind.LivePastTheCap, true)]
  [Arguments(LeftBehind.AwaitingPositions, true)]
  [Arguments(LeftBehind.AwaitingPositionsSomewhere, true)]
  [Arguments(LeftBehind.TooLargeToSend, true)]
  public async Task Ordinary_TheAnswersLastBundle_SaysWhetherItLeftSomethingBehindAsync(LeftBehind left, bool expected) {
    var archive = new FakeArchive();
    _ = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    _ = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1);
    List<RedeliveryEvent> live = [_evt(_s3, version: 1, seq: 3)];
    var options = new RedeliveryPumpOptions { MaxInnerEventsPerComposite = 1 };
    long? transportLimit = null;
    switch (left) {
      case LeftBehind.PastTheArchiveBudget:
        options.MaxArchiveObjectsPerAnswer = 1;
        break;
      case LeftBehind.Unreadable:
        archive.Unreadable.Add((_s2, 1));
        break;
      case LeftBehind.ArchivedPastTheCap:
        options.MaxEventsPerRequest = 1;
        break;
      case LeftBehind.LivePastTheCap:
        options.MaxEventsPerRequest = 3;
        live.Add(_evt(_s3, version: 2, seq: 4));
        break;
      case LeftBehind.AwaitingPositions:
        archive.Awaiting.Add(_s2);
        break;
      case LeftBehind.AwaitingPositionsSomewhere:
        archive.PositionsStillAwaited = true;
        break;
      case LeftBehind.TooLargeToSend:
        live.Add(_evt(_s3, version: 2, seq: 4) with { EventData = "{\"pad\":\"" + new string('x', 50_000) + "\"}" });
        transportLimit = 40_000;
        break;
      default:
        break;
    }
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator { Events = live }, serializer, archive, options, transportLimit: transportLimit);

    await _receptor(sp).HandleAsync(_request(streams: [_s1, _s2, _s3]));

    await Assert.That(serializer.Composites).IsNotEmpty();
    await Assert.That(serializer.Composites[..^1].Any(c => c.AnswerMoreRemains)).IsFalse()
      .Because("an earlier bundle says only that more of the answer follows");
    await Assert.That(serializer.Composites[^1].AnswerMoreRemains).IsEqualTo(expected)
      .Because("the requester gives up on nothing from an answer that left something it was asked for behind");
  }

  [Test]
  [Arguments(LeftBehind.Nothing, false)]
  [Arguments(LeftBehind.Unreadable, true)]
  [Arguments(LeftBehind.AwaitingPositionsSomewhere, true)]
  public async Task Window_ThatPassedAnEventItCouldNotCarry_SaysItLeftSomethingBehindAsync(LeftBehind left, bool expected) {
    var archive = new FakeArchive();
    _ = archive.Hold(_s1, 1, 1, firstVersion: 1);
    _ = archive.Hold(_s2, 1, 2, firstVersion: 1);
    if (left == LeftBehind.Unreadable) {
      archive.Unreadable.Add((_s1, 1));
    }
    archive.PositionsStillAwaited = left == LeftBehind.AwaitingPositionsSomewhere;
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive);

    await _receptor(sp).HandleAsync(_window(TrackedGuid.New().Value, from: null));

    await Assert.That(serializer.Composites[^1].AnswerMoreRemains).IsEqualTo(expected);
  }

  [Test]
  public async Task Ordinary_AStreamAlsoHeldLive_IsNamedPartialOnItsArchivedBundle_AndAStreamArchivedWholeIsNotAsync() {
    var archive = new FakeArchive();
    var prefix = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    var whole = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1);
    archive.AlsoLive.Add(_s1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator { Events = [_evt(_s1, version: 2, seq: 3)] }, serializer, archive);

    await _receptor(sp).HandleAsync(_request(streams: [_s1, _s2]));

    await Assert.That(serializer.Composites[0].InnerEventIds).IsEquivalentTo([prefix, whole]);
    await Assert.That(serializer.Composites[0].AnsweredPartialStreamIds).IsEquivalentTo([_s1])
      .Because("the stream's tail is live and rides a later bundle, so its archived prefix alone proves nothing of it (#2977); "
             + "a stream archived whole is carried whole");
  }

  [Test]
  public async Task Ordinary_TheArchiveBudgetInBytes_StopsAtTheObjectPastIt_ButAlwaysReadsTheFirstAsync() {
    var archive = new FakeArchive();
    var big = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1, objectBytes: 500);
    _ = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1, objectBytes: 1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive,
      new RedeliveryPumpOptions { MaxArchiveBytesPerAnswer = 100 });

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([big])
      .Because("the first object is read whatever its size, so an answer always makes progress; after it the budget is spent");
  }

  [Test]
  public async Task Ordinary_AnArchiveObjectThatCannotBeRead_IsLeftOut_ItsStreamNamedPartial_AndCountedAsync() {
    var archive = new FakeArchive();
    var kept = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    _ = archive.Hold(_s1, version: 2, seq: 2, firstVersion: 2);
    var other = archive.Hold(_s2, version: 1, seq: 3, firstVersion: 1);
    archive.Unreadable.Add((_s1, 2));
    var serializer = new CaptureSerializer();
    var metrics = _metrics(out var meters);
    await using var ownedMeters = meters;
    using var refused = new MetricProbe(metrics.RedeliveryEventsRefused.Instrument, "reason");
    await using var sp = _provider(new FakeCoordinator(), serializer, archive, metrics: metrics);

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    var bundle = serializer.Composites.Single();
    await Assert.That(bundle.InnerEventIds).IsEquivalentTo([kept, other])
      .Because("an event whose object cannot be read is never shipped; the rest of the answer is");
    await Assert.That(bundle.AnsweredPartialStreamIds).IsEquivalentTo([_s1])
      .Because("the stream is carried only in part, so a bundle that changed nothing never marks it: it stays a deficit");
    await Assert.That(refused.Total(StreamIntegrityMetrics.REFUSED_ARCHIVE_UNREADABLE)).IsEqualTo(1L)
      .Because("each archived event left out is counted, so the deficit is reported at the origin too");
  }

  [Test]
  public async Task Ordinary_ArchivedPositionsPastTheBound_StopTheAnswer_AndNameEveryStreamItCarriedPartialAsync() {
    var archive = new FakeArchive();
    var e1 = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    var e2 = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1);
    _ = archive.Hold(_s3, version: 1, seq: 3, firstVersion: 1);
    var coordinator = new FakeCoordinator { Events = [_evt(_s3, version: 2, seq: 4)] };
    var serializer = new CaptureSerializer();
    var metrics = _metrics(out var meters);
    await using var ownedMeters = meters;
    using var capped = new MetricProbe(metrics.RedeliveryAnswersCapped.Instrument, "kind");
    await using var sp = _provider(coordinator, serializer, archive, new RedeliveryPumpOptions { MaxEventsPerRequest = 2 }, metrics);

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([e1, e2])
      .Because("the archived positions take the request's bound in commit order, and the answer stops there");
    await Assert.That(serializer.Composites.SelectMany(c => c.AnsweredPartialStreamIds ?? []).Distinct()).IsEquivalentTo([_s1, _s2])
      .Because("more archived history lies past the bound, so no stream the answer carried can be shown whole");
    await Assert.That(coordinator.Requests).IsEmpty().Because("the bound is spent: the live store is not read");
    await Assert.That(capped.Total("ordinary")).IsEqualTo(1L).Because("an answer stopped at the bound is counted (#2098)");
  }

  [Test]
  public async Task Ordinary_ArchivedPositionsPastTheBound_OnAHostWithoutMetrics_StillStopTheAnswerAsync() {
    var archive = new FakeArchive();
    var e1 = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    _ = archive.Hold(_s2, version: 1, seq: 2, firstVersion: 1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive, new RedeliveryPumpOptions { MaxEventsPerRequest = 1 });

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([e1]);
    await Assert.That(serializer.Composites.Single().AnsweredPartialStreamIds).IsEquivalentTo([_s1]);
  }

  [Test]
  public async Task Ordinary_ANamedStreamWhoseArchiveAwaitsItsPositions_IsCarriedOnlyInPartAsync() {
    var archive = new FakeArchive();
    var held = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    archive.Awaiting.Add(_s1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive);

    await _receptor(sp).HandleAsync(_request(streams: [_s1]));

    await Assert.That(serializer.Composites.Single().InnerEventIds).IsEquivalentTo([held]);
    await Assert.That(serializer.Composites.Single().AnsweredPartialStreamIds).IsEquivalentTo([_s1])
      .Because("an archive object of the stream still awaits the read-back of its positions (#2708), so its events cannot be selected yet");
  }

  [Test]
  public async Task Ordinary_ANamedEventHeldOnlyInTheArchive_IsShipped_AndItsStreamIsNotAskedOverTheWindowAsync() {
    var archive = new FakeArchive();
    var missing = archive.Hold(_s1, version: 3, seq: 3, firstVersion: 1);
    var coordinator = new FakeCoordinator { Events = [_evt(_s1, version: 4, seq: 4)] };
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive);

    await _receptor(sp).HandleAsync(_request(streams: [_s1]) with { EventIds = [missing] });

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([missing])
      .Because("the named missing event lives in the archive, and it is the one the stream needs (#2103)");
    await Assert.That(coordinator.Requests.Any(r => r.EventIds is null)).IsFalse()
      .Because("the archive reached the stream, so it is not answered over the window as well");
  }

  [Test]
  public async Task Ordinary_ArchivedEventsAcrossPages_ReadEachObjectOnce_AndNameTheStreamThatRunsAcrossThemAsync() {
    var archive = new FakeArchive();
    Guid[] first = [archive.Hold(_s1, 1, 1, firstVersion: 1), archive.Hold(_s1, 2, 2, firstVersion: 1), archive.Hold(_s1, 3, 3, firstVersion: 1)];
    var second = archive.Hold(_s1, 4, 4, firstVersion: 4);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive, new RedeliveryPumpOptions { SelectPageSize = 2 });

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([.. first, second]);
    await Assert.That(archive.ReadCalls.Select(r => r.Count)).IsEquivalentTo([3, 1])
      .Because("a page never splits an archive object, so each object is read once, even one larger than a page");
    await Assert.That(serializer.Composites.All(c => c.AnsweredPartialStreamIds?.Contains(_s1) == true)).IsTrue()
      .Because("the stream runs across the pages, so no page carries it whole");
  }

  [Test]
  public async Task Ordinary_AnArchiveHoldingNothingOfTheSelection_AnswersFromTheLiveStoreAsBeforeAsync() {
    var live = _evt(_s1, version: 1, seq: 1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator { Events = [live] }, serializer, new FakeArchive());

    await _receptor(sp).HandleAsync(_request(streams: [_s1]));

    await Assert.That(serializer.Composites.Single().InnerEventIds).IsEquivalentTo([live.EventId]);
    await Assert.That(serializer.Composites.Single().AnsweredPartialStreamIds).IsNull()
      .Because("nothing of the stream is archived, so the live bundle carries it whole, as before");
  }

  [Test]
  public async Task Ordinary_APageWhoseObjectsAreAllPastTheBudget_PublishesNothingForItAsync() {
    var archive = new FakeArchive();
    Guid[] first = [archive.Hold(_s1, 1, 1, firstVersion: 1), archive.Hold(_s1, 2, 2, firstVersion: 1)];
    _ = archive.Hold(_s2, 1, 3, firstVersion: 1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive,
      new RedeliveryPumpOptions { SelectPageSize = 2, MaxArchiveObjectsPerAnswer = 1 });

    await _receptor(sp).HandleAsync(_request(types: [TYPE]));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo(first)
      .Because("the second page's only object is past the budget: nothing of it is read or published");
    await Assert.That(archive.ReadCalls.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Ordinary_TheBoundSpentOnTheNamedEvents_LeavesTheWindowFallbackNothingToReadAsync() {
    var archive = new FakeArchive();
    var named = archive.Hold(_s1, 1, 1, firstVersion: 1);
    _ = archive.Hold(_s2, 1, 2, firstVersion: 1);
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive, new RedeliveryPumpOptions { MaxEventsPerRequest = 1 });

    await _receptor(sp).HandleAsync(_request(streams: [_s1, _s2]) with { EventIds = [named, TrackedGuid.New().Value] });

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).IsEquivalentTo([named]);
    await Assert.That(archive.Selections).Count().IsEqualTo(1)
      .Because("the named event took the whole bound, so the stream answered over the window reads nothing more");
  }

  // ── the window ────────────────────────────────────────────────────────────────────────

  [Test]
  public async Task Window_MergesArchivedAndLiveEventsInCommitOrder_AndAnswersWhereItStoppedAsync() {
    var archive = new FakeArchive();
    var a1 = archive.Hold(_s1, version: 1, seq: 1, firstVersion: 1);
    var a3 = archive.Hold(_s2, version: 1, seq: 3, firstVersion: 1);
    var coordinator = new FakeCoordinator { Events = [_evt(_s3, 1, 2), _evt(_s3, 2, 4)] };
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive, new RedeliveryPumpOptions { SelectPageSize = 2 });

    await _receptor(sp).HandleAsync(_window(TrackedGuid.New().Value, from: null));

    await Assert.That(serializer.Composites.Select(c => string.Join(',', c.InnerCommitSequences!.Order()))).IsEquivalentTo(["1,2", "3,4"])
      .Because("each page takes the next positions of both sources in commit order");
    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).Contains(a1);
    await Assert.That(serializer.Composites.SelectMany(c => c.InnerEventIds)).Contains(a3);
    var answer = serializer.Answers.Single().Payload;
    await Assert.That(answer.StoppedAtCommitSequence).IsEqualTo(4L);
    await Assert.That(answer.FirstCommitSequence).IsEqualTo(1L);
    await Assert.That(answer.HasMore).IsFalse();
    await Assert.That(answer.EventCount).IsEqualTo(4);
    await Assert.That(archive.Selections[0].ToCommitSequence).IsEqualTo(4L)
      .Because("a full live page bounds the archive's selection, so neither source runs past the other");
  }

  [Test]
  public async Task Window_StoppedByTheArchiveBudget_EndsJustBelowWhatItLeft_AndTheNextWindowReadsOnAsync() {
    var archive = new FakeArchive();
    _ = archive.Hold(_s1, 1, 1, firstVersion: 1);
    _ = archive.Hold(_s2, 1, 3, firstVersion: 1);
    _ = archive.Hold(_s3, 1, 5, firstVersion: 1);
    var coordinator = new FakeCoordinator { Events = [_evt(_s1, 2, 2), _evt(_s2, 2, 4), _evt(_s3, 2, 6)] };
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive,
      new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 2, ArchiveBudgetsPerBackfillAnswer = 1 });
    var receptor = _receptor(sp);
    var backfill = TrackedGuid.New().Value;

    await receptor.HandleAsync(_window(backfill, from: null));
    var first = serializer.Answers[^1].Payload;

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerCommitSequences!).Order()).IsEquivalentTo([(long?)1, 2, 3, 4])
      .Because("the third archive object is past the budget, so the window ends just below it, live events included");
    await Assert.That(first.StoppedAtCommitSequence).IsEqualTo(4L);
    await Assert.That(first.HasMore).IsTrue().Because("an answer stopped at its budget never truncates silently (#2098)");

    await receptor.HandleAsync(_window(backfill, from: first.StoppedAtCommitSequence) with { BackfillWindow = 2 });
    var second = serializer.Answers[^1].Payload;

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerCommitSequences!).Order()).IsEquivalentTo([(long?)1, 2, 3, 4, 5, 6])
      .Because("the next window reads on from where the first stopped");
    await Assert.That(second.HasMore).IsFalse();
  }

  /// <summary>
  /// #3073 (owner's decision): a backfill window answer reads several of the archive read budgets an ordinary answer reads,
  /// bounded by its own total of stored bytes, so a deficit many times one budget closes in a few windows instead of one
  /// budget's worth per window; and no answer reads past its byte bound.
  /// </summary>
  [Test]
  public async Task Window_ReadsSeveralArchiveBudgets_WithinItsByteBound_SoALargeDeficitClosesInFewWindowsAsync() {
    var archive = new FakeArchive();
    for (var i = 0; i < 64; i++) {
      _ = archive.Hold(TrackedGuid.New().Value, 1, i + 1, firstVersion: 1, objectBytes: 10);
    }
    var coordinator = new FakeCoordinator();
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive, new RedeliveryPumpOptions {
      MaxArchiveObjectsPerAnswer = 2,
      ArchiveBudgetsPerBackfillAnswer = 8,
      MaxArchiveBytesPerBackfillAnswer = 1_000,
    });
    var receptor = _receptor(sp);
    var backfill = TrackedGuid.New().Value;

    var windows = 0;
    var perWindow = new List<int>();
    long? from = null;
    var more = true;
    while (more && windows < 100) {
      var before = archive.ObjectsRead;
      await receptor.HandleAsync(_window(backfill, from) with { BackfillWindow = ++windows });
      var answer = serializer.Answers[^1].Payload;
      perWindow.Add(archive.ObjectsRead - before);
      (from, more) = (answer.StoppedAtCommitSequence, answer.HasMore);
    }

    await Assert.That(serializer.Composites.Sum(c => c.InnerCommitSequences!.Count)).IsEqualTo(64);
    await Assert.That(windows).IsLessThanOrEqualTo(4)
      .Because("each window reads eight budgets of two objects: sixty-four objects close in four windows, not thirty-two");
    await Assert.That(perWindow.Max()).IsEqualTo(16).Because("eight budgets of two objects each");

    // The byte bound binds first: objects of 300 stored bytes, a bound of 1,000.
    var heavy = new FakeArchive();
    for (var i = 0; i < 10; i++) {
      _ = heavy.Hold(TrackedGuid.New().Value, 1, i + 1, firstVersion: 1, objectBytes: 300);
    }
    var heavySerializer = new CaptureSerializer();
    await using var heavySp = _provider(new FakeCoordinator(), heavySerializer, heavy, new RedeliveryPumpOptions {
      MaxArchiveObjectsPerAnswer = 2,
      ArchiveBudgetsPerBackfillAnswer = 8,
      MaxArchiveBytesPerBackfillAnswer = 1_000,
    });

    await _receptor(heavySp).HandleAsync(_window(TrackedGuid.New().Value, from: null));

    await Assert.That(heavy.ObjectsRead * 300L).IsLessThanOrEqualTo(1_000L)
      .Because("no answer reads past its total of stored bytes");
    await Assert.That(heavy.ObjectsRead).IsEqualTo(3);
    await Assert.That(heavySerializer.Answers[^1].Payload.HasMore).IsTrue();
  }

  [Test]
  public async Task Window_AnArchivedEventThatCannotBeRead_IsPassed_NotShipped_AndItsStreamNamedPartialAsync() {
    var archive = new FakeArchive();
    _ = archive.Hold(_s1, 1, 1, firstVersion: 1);
    var kept = archive.Hold(_s2, 1, 2, firstVersion: 1);
    var later = archive.Hold(_s1, 2, 3, firstVersion: 2);
    archive.Unreadable.Add((_s1, 1));
    var serializer = new CaptureSerializer();
    await using var sp = _provider(new FakeCoordinator(), serializer, archive);

    await _receptor(sp).HandleAsync(_window(TrackedGuid.New().Value, from: null));

    await Assert.That(serializer.Composites.Single().InnerEventIds).IsEquivalentTo([kept, later]);
    await Assert.That(serializer.Composites.Single().AnsweredPartialStreamIds).IsEquivalentTo([_s1])
      .Because("the window passes the unreadable event and says the stream it carried the rest of only in part");
    var answer = serializer.Answers.Single().Payload;
    await Assert.That(answer.StoppedAtCommitSequence).IsEqualTo(3L);
    await Assert.That(answer.HasMore).IsFalse().Because("the window does not stop on an unreadable object for good");
  }

  [Test]
  public async Task Window_WithNoArchive_AnswersAsBeforeAsync() {
    var coordinator = new FakeCoordinator { Events = [_evt(_s1, 1, 1), _evt(_s1, 2, 2)] };
    var serializer = new CaptureSerializer();
    await using var sp = _provider(coordinator, serializer, archive: null);

    await _receptor(sp).HandleAsync(_window(TrackedGuid.New().Value, from: null));

    await Assert.That(serializer.Composites.SelectMany(c => c.InnerCommitSequences!)).IsEquivalentTo([(long?)1, 2]);
    await Assert.That(serializer.Answers.Single().Payload.HasMore).IsFalse();
  }

  // ── harness ───────────────────────────────────────────────────────────────────────────

  private static RequestRedeliveryCommand _request(
      IReadOnlyList<Guid>? streams = null, IReadOnlyList<string>? types = null, long? from = null, long? to = null) => new() {
        RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
        StreamIds = streams,
        EventTypes = types,
        FromCommitSequence = from,
        ToCommitSequence = to,
        RequesterService = "damaged-svc",
        Topic = "events-topic",
        AcceptsStreamSpanningBundles = true,
      };

  private static RequestRedeliveryCommand _window(Guid backfill, long? from) => new() {
    RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
    EventTypes = [TYPE],
    FromCommitSequence = from,
    RequesterService = "damaged-svc",
    Topic = "events-topic",
    BackfillId = backfill,
    BackfillWindow = 1,
    StateOnly = true,
  };

  private static RedeliveryRequestReceptor _receptor(ServiceProvider sp) =>
    new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);

  private static ServiceProvider _provider(
      FakeCoordinator coordinator, CaptureSerializer serializer, FakeArchive? archive,
      RedeliveryPumpOptions? options = null, StreamIntegrityMetrics? metrics = null, long? transportLimit = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<ITransport>(new CaptureTransport { MaxMessageSizeBytes = transportLimit });
    services.AddSingleton<IEnvelopeSerializer>(serializer);
    services.AddSingleton(options ?? new RedeliveryPumpOptions());
    services.AddSingleton(Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }));
    services.AddSingleton<IServiceInstanceProvider>(new NamedInstance("orders-svc"));
    if (archive is not null) {
      services.AddSingleton<IArchivedRedeliverySource>(archive);
    }
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    return services.BuildServiceProvider();
  }

  private static StreamIntegrityMetrics _metrics(out ServiceProvider meterServices) {
    meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
    return new StreamIntegrityMetrics(new WhizbangMetrics(meterServices.GetRequiredService<IMeterFactory>()));
  }

  private static RedeliveryEvent _evt(Guid streamId, long version, long seq) => new() {
    EventId = TrackedGuid.New().Value,
    StreamId = streamId,
    Version = version,
    CommitSequence = seq,
    EventType = TYPE,
    EventData = /*lang=json,strict*/ "{\"seeded\":true}",
    Metadata = "{}",
  };

  /// <summary>
  /// An archive with the real contract: positions in commit order within the window, at most the bound; a read takes each
  /// object once, in the order given, while the budget admits it.
  /// </summary>
  private sealed class FakeArchive : IArchivedRedeliverySource {
    private readonly List<(ArchivedRedeliveryPosition Position, RedeliveryEvent Event, long Bytes)> _held = [];
    public HashSet<(Guid Stream, long FirstVersion)> Unreadable { get; } = [];
    public List<Guid> Awaiting { get; } = [];
    public List<Guid> AlsoLive { get; } = [];
    public bool PositionsStillAwaited { get; set; }
    public List<RedeliveryRequest> Selections { get; } = [];
    public List<IReadOnlyList<ArchivedRedeliveryPosition>> ReadCalls { get; } = [];
    public int ObjectsRead { get; private set; }

    public Guid Hold(Guid stream, long version, long seq, long firstVersion, long objectBytes = 1) {
      var evt = _evt(stream, version, seq);
      _held.Add((new ArchivedRedeliveryPosition(evt.EventId, stream, seq, firstVersion), evt, objectBytes));
      return evt.EventId;
    }

    public Task<ArchivedRedeliverySelection> SelectAsync(RedeliveryRequest request, CancellationToken cancellationToken = default) {
      Selections.Add(request);
      var query = _held.Select(h => h.Position)
        .Where(p => p.CommitSequence > (request.FromCommitSequence ?? -1)
          && (request.ToCommitSequence is not { } to || p.CommitSequence <= to)
          && (request.StreamIds is not { Count: > 0 } s || s.Contains(p.StreamId))
          && (request.EventIds is not { Count: > 0 } ids || ids.Contains(p.EventId)))
        .OrderBy(p => p.CommitSequence).Take(request.MaxEvents);
      List<Guid> awaiting = [.. Awaiting.Where(a => request.StreamIds?.Contains(a) == true)];
      return Task.FromResult(new ArchivedRedeliverySelection([.. query], awaiting) {
        StreamsWithLiveEvents = [.. AlsoLive],
        PositionsStillAwaited = PositionsStillAwaited,
      });
    }

    public Task<ArchivedRedeliveryRead> ReadAsync(
        IReadOnlyList<ArchivedRedeliveryPosition> positions, RedeliveryRequest request, ArchivedRedeliveryBudget budget,
        CancellationToken cancellationToken = default) {
      ReadCalls.Add(positions);
      var events = new List<RedeliveryEvent>();
      var deferred = new List<ArchivedRedeliveryPosition>();
      var unreadable = new List<ArchivedRedeliveryPosition>();
      var failed = new List<ArchivedObjectFailure>();
      foreach (var group in positions.GroupBy(p => p.ObjectKey!.Value)) {
        var bytes = _held.First(h => h.Position.ObjectKey == group.Key).Bytes;
        if (!budget.TryTake(bytes)) {
          deferred.AddRange(group);
          continue;
        }
        ObjectsRead++;
        if (Unreadable.Contains(group.Key)) {
          unreadable.AddRange(group);
          failed.Add(new ArchivedObjectFailure(group.Key.Stream, group.Key.FirstVersion, "gone"));
          continue;
        }
        events.AddRange(group.Select(p => _held.Single(h => h.Position.EventId == p.EventId).Event));
      }
      return Task.FromResult(new ArchivedRedeliveryRead(
        [.. events.OrderBy(e => e.StreamId).ThenBy(e => e.Version)], deferred, unreadable, failed));
    }
  }

  /// <summary>The live selection with its real contracts: the window's bounds, the streams and events, either order.</summary>
  private sealed class FakeCoordinator : IWorkCoordinator {
    public List<RedeliveryRequest> Requests { get; } = [];
    public IReadOnlyList<RedeliveryEvent> Events { get; init; } = [];
    public Guid LocalServiceId { get; } = TrackedGuid.New().Value;

    public Task<IReadOnlyList<RedeliveryEvent>> SelectRedeliveryEventsAsync(RedeliveryRequest request, CancellationToken cancellationToken = default) {
      Requests.Add(request);
      var query = Events
        .Where(e => e.CommitSequence > (request.FromCommitSequence ?? -1)
          && (request.ToCommitSequence is not { } to || e.CommitSequence <= to)
          && (request.StreamIds is not { Count: > 0 } s || s.Contains(e.StreamId))
          && (request.EventIds is not { Count: > 0 } ids || ids.Contains(e.EventId)));
      if (request.OrderByCommitSequence) {
        query = query.OrderBy(e => e.CommitSequence);
      } else {
        query = query.OrderBy(e => e.StreamId).ThenBy(e => e.Version);
        if (request.AfterStreamId is { } afterStream) {
          var afterVersion = request.AfterVersion ?? 0L;
          query = query.Where(e => e.StreamId.CompareTo(afterStream) > 0 || (e.StreamId == afterStream && e.Version > afterVersion));
        }
      }
      return Task.FromResult<IReadOnlyList<RedeliveryEvent>>([.. query.Take(request.MaxEvents)]);
    }

    public Task<long?> GetRedeliveryHeadCommitSequenceAsync(IReadOnlyList<string> eventTypes, CancellationToken cancellationToken = default) =>
      Task.FromResult(Events.Count == 0 ? null : Events.Max(e => e.CommitSequence));

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(LocalServiceId);
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  private sealed class CaptureSerializer : IEnvelopeSerializer {
    private readonly System.Text.Json.JsonSerializerOptions _json = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    public List<RedeliveryComposite> Composites { get; } = [];
    public List<IMessageEnvelope<BackfillWindowAnswer>> Answers { get; } = [];

    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      if (envelope is IMessageEnvelope<RedeliveryComposite> composite) {
        Composites.Add(composite.Payload);
      } else {
        Answers.Add((IMessageEnvelope<BackfillWindowAnswer>)envelope);
      }
      var payloadType = envelope.Payload!.GetType();
      return new SerializedEnvelope(
        new MessageEnvelope<System.Text.Json.JsonElement> {
          MessageId = envelope.MessageId,
          // The composite as it is written, which a limited transport's bundles are measured by.
          Payload = envelope.Payload is RedeliveryComposite written
            ? System.Text.Json.JsonSerializer.SerializeToElement(written, _json.GetTypeInfo(typeof(RedeliveryComposite)))
            : default,
          Hops = [.. envelope.Hops],
          DispatchContext = envelope.DispatchContext,
          Target = envelope.Target,
          StateOnly = envelope.StateOnly,
        },
        $"Whizbang.Core.Observability.MessageEnvelope`1[[{payloadType.AssemblyQualifiedName}]], Whizbang.Core",
        payloadType.AssemblyQualifiedName!);
    }

    public object DeserializeMessage(MessageEnvelope<System.Text.Json.JsonElement> jsonEnvelope, string messageTypeName) =>
      throw new NotSupportedException();
  }

  private sealed class CaptureTransport : ITransport {
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public long? MaxMessageSizeBytes { get; init; }
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  private sealed class NamedInstance(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.Parse("0d000000-0000-0000-0000-00000000000d");
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  /// <summary>Reads one passive counter's cumulative totals by one tag, pinned to that instrument instance.</summary>
  private sealed class MetricProbe : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _totals = new(StringComparer.Ordinal);

    public MetricProbe(Instrument instrument, string tagKey) {
      _listener.InstrumentPublished = (published, l) => {
        if (ReferenceEquals(published, instrument)) {
          l.EnableMeasurementEvents(published);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        var tag = string.Empty;
        foreach (var kv in tags) {
          if (kv.Key == tagKey) {
            tag = kv.Value as string ?? string.Empty;
          }
        }
        lock (_totals) {
          _totals[tag] = value;
        }
      });
      _listener.Start();
    }

    public long Total(string tag) {
      _listener.RecordObservableInstruments();
      lock (_totals) {
        return _totals.TryGetValue(tag, out var total) ? total : 0;
      }
    }

    public void Dispose() => _listener.Dispose();
  }
}
