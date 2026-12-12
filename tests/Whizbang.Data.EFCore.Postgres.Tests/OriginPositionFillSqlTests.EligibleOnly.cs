// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2862: the fill asks an origin only about the events an integrity digest counts, passes the rest without asking, reads
/// past the rows it does not ask about (up to a bound) so a batch is not spent on them, drops the unknown answers it holds
/// for events no digest counts, sizes a catch-up cycle to the backlog, and says what it passed, so repeated unknown answers
/// read apart from nothing to fill.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
public partial class OriginPositionFillSqlTests {
  private const string EXEMPT_TYPE = "Whizbang.Core.SystemEvents.EventAudited, Whizbang.Core";
  private const int AT_MOST_ONCE = 32;

  /// <summary>
  /// #3045: the fill asks every event the checkpoint counts, an ephemeral one too: the origin's checkpoint counts it, so
  /// held without its position it read short in every recount until something positioned it. An exempt type and an event
  /// delivered at most once enter no count, and are passed unasked. Named Ask_AsksOnlyEventsADigestCounts_AndPassesTheRestUnaskedAsync
  /// until #3045 (the fill then asked by the digest rule); migrations 976 and 1177, whose text is fixed, link the function's
  /// earlier definitions to it by that name (baselined in .github/scripts/tests-tag-link-baseline.txt).
  /// </summary>
  [Test]
  public async Task Ask_AsksEveryEventTheCheckpointCounts_EphemeralOnesToo_AndPassesTheRestUnaskedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var first = await _seedAsync(conn, origin, null, minutesAgo: 60);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 59, type: EXEMPT_TYPE);
    var ephemeral = await _seedAsync(conn, origin, null, minutesAgo: 58, flags: EPHEMERAL);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 57, flags: AT_MOST_ONCE);
    var last = await _seedAsync(conn, origin, null, minutesAgo: 56);

    var ask = await _store().AskAsync(10, 10, TimeSpan.FromMinutes(30), null, _t0, CancellationToken.None);
    var older = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _t0.AddHours(1), CancellationToken.None);

    await Assert.That(ask!.EventIds).IsEquivalentTo([first, ephemeral, last], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the checkpoint counts an ephemeral event, so the fill positions it; an exempt type and an event delivered at most once enter no count");
    await Assert.That(ask.PassedIneligible).IsEqualTo(2);
    await Assert.That(ask.PassedUnknown).IsEqualTo(0);
    await Assert.That(ask.LapEnded).IsTrue();
    await Assert.That(older!.EventIds).IsEquivalentTo([first, ephemeral, last], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the form an instance of the previous release calls asks the same events");
  }

  [Test]
  public async Task Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var unknown = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      unknown.Add(await _seedAsync(conn, origin, null, minutesAgo: 60 - i));
    }
    var askable = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      askable.Add(await _seedAsync(conn, origin, null, minutesAgo: 50 - i));
    }
    await _fillAsync(conn, origin, [], [], unknown: [.. unknown]);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET recorded_at = '{_t0.AddHours(-1):O}'");
    var store = _store();

    var first = await store.AskAsync(2, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0, CancellationToken.None);
    var second = await store.AskAsync(2, 10, TimeSpan.FromMinutes(30), TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(first!.EventIds).IsEquivalentTo(askable.Take(2).ToList(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the three rows answered unknown are read past, so the batch still carries its two askable events");
    await Assert.That(first.PassedUnknown).IsEqualTo(3);
    await Assert.That(first.LapEnded).IsFalse().Because("the batch stopped at its second askable event, short of the end");
    await Assert.That(second!.EventIds).IsEquivalentTo([askable[2]]).Because("the cursor stands on the last event the batch took");
    await Assert.That(second.PassedUnknown).IsEqualTo(0);
    await Assert.That(second.LapEnded).IsTrue();
  }

  [Test]
  public async Task Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var exempt = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      exempt.Add(await _seedAsync(conn, origin, null, minutesAgo: 60 - i, type: EXEMPT_TYPE));
    }
    var askable = await _seedAsync(conn, origin, null, minutesAgo: 50);
    var store = _store();

    var first = await store.AskAsync(1, 2, TimeSpan.FromMinutes(30), null, _t0, CancellationToken.None);
    var second = await store.AskAsync(1, 2, TimeSpan.FromMinutes(30), null, _t0, CancellationToken.None);

    await Assert.That(first!.EventIds).IsEmpty().Because("the read bound of two rows is reached on rows no digest counts");
    await Assert.That(first.PassedIneligible).IsEqualTo(2);
    await Assert.That(first.LapEnded).IsFalse();
    await Assert.That(second!.EventIds).IsEquivalentTo([askable]).Because("the walk moved past the rows the first batch read");
    await Assert.That(second.PassedIneligible).IsEqualTo(1);
  }

  [Test]
  public async Task DropIneligibleUnknowns_ForgetsTheAnswersForEventsNoDigestCounts_AndKeepsTheRestAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var counted = await _seedAsync(conn, origin, null, minutesAgo: 60);
    var exempt = await _seedAsync(conn, origin, null, minutesAgo: 59, type: EXEMPT_TYPE);
    var ephemeral = await _seedAsync(conn, origin, null, minutesAgo: 58, flags: EPHEMERAL);
    await _fillAsync(conn, origin, [], [], unknown: [counted, exempt, ephemeral]);

    var dropped = await _scalarAsync(conn, "SELECT _wh_drop_ineligible_position_unknowns()");
    var again = await _scalarAsync(conn, "SELECT _wh_drop_ineligible_position_unknowns()");

    await Assert.That(dropped).IsEqualTo(2L).Because("an answer about an event no comparison reads decides nothing");
    await Assert.That(again).IsEqualTo(0L);
    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = '{counted}'"))
      .IsEqualTo(1L).Because("the unknown answer for an event a digest counts stays, and is rechecked as before");
  }

  /// <summary>
  /// #2862: a catching-up cycle sends the requests that drain the whole backlog within <c>CatchUpTarget</c> at the
  /// maintenance interval, between the base budget and <c>CatchUpMaxBatchesPerCycle</c>.
  /// </summary>
  [Test]
  [Arguments(30, 100, 4)]
  [Arguments(30, 3, 3)]
  [Arguments(120, 100, 2)]
  public async Task Step_ACatchingUpCycle_SendsWhatDrainsTheBacklogWithinTheTarget_BetweenTheBaseAndTheCapAsync(
      int targetMinutes, int cap, int expectedBatches) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var i = 0; i < 12; i++) {
      _ = await _seedAsync(conn, origin, null, minutesAgo: 60 - i);
    }
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "busy-svc", _t0, "busy.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 1, MaxBatchesPerCycle = 2, CatchUpBacklog = 1, CatchUpMaxBatchesPerCycle = cap,
        CatchUpTarget = TimeSpan.FromMinutes(targetMinutes),
      },
    };
    await using var services = _services(options, transport, tracker, metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance)
      .FillAsync(services, TimeSpan.FromMinutes(10), CancellationToken.None);

    await Assert.That(cycle.Batches).IsEqualTo(expectedBatches)
      .Because("twelve held events, one per request, over the cycles the target allows at a ten-minute interval");
    await Assert.That(transport.Published.Count(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true))
      .IsEqualTo(expectedBatches);
  }

  [Test]
  public async Task Step_RunInTheMaintenanceCycle_SizesItsBudgetAtThatCyclesIntervalAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var i = 0; i < 12; i++) {
      _ = await _seedAsync(conn, origin, null, minutesAgo: 60 - i);
    }
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "busy-svc", _t0, "busy.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = {
        BatchSize = 1, MaxBatchesPerCycle = 1, CatchUpBacklog = 1, CatchUpMaxBatchesPerCycle = 100,
        CatchUpTarget = TimeSpan.FromMinutes(40),
      },
    };
    await using var services = _services(options, transport, tracker, metrics: null);

    await new OriginPositionFillStep(NullLogger.Instance).RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = _t0,
      Interval = TimeSpan.FromMinutes(10),
    });

    await Assert.That(transport.Published.Count(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true))
      .IsEqualTo(3).Because("four cycles fit the forty-minute target at a ten-minute interval: twelve events, three a cycle");
  }

  [Test]
  public async Task Step_SaysWhatItPassed_SoRepeatedUnknownAnswersReadApartFromNothingToFillAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var first = await _seedAsync(conn, origin, null, minutesAgo: 60);
    var second = await _seedAsync(conn, origin, null, minutesAgo: 59);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 58, type: EXEMPT_TYPE);
    await _fillAsync(conn, origin, [], [], unknown: [first, second]);
    // Answered an hour before the step's clock (the services' fake time), so within the recheck interval.
    await _execAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = '2026-11-23T11:00:00Z'");
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    await using var services = _services(new StreamIntegrityOptions(), transport, tracker, metrics: null);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    var cycle = await step.FillAsync(services, CancellationToken.None);
    var idle = await step.FillAsync(services, CancellationToken.None);

    await Assert.That(transport.Published).IsEmpty();
    await Assert.That(cycle.PassedUnknown).IsEqualTo(2);
    await Assert.That(cycle.PassedIneligible).IsEqualTo(1);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains("2 already answered unknown", StringComparison.Ordinal)
        && e.Message.Contains("1 that no integrity comparison reads", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a cycle that asked nothing because every held event was answered unknown says so");
    await Assert.That(idle).IsEqualTo(new OriginPositionFillCycle(0, 0, "caught-up"));
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("nothing to fill", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a cycle with nothing due says that, apart from one that passed only unknown answers");
  }

  [Test]
  public async Task AnswerReceptor_SaysHowManyWereAnsweredUnknownAgain_ApartFromTheNewOnesAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var repeated = await _seedAsync(conn, origin, null, minutesAgo: 60);
    var fresh = await _seedAsync(conn, origin, null, minutesAgo: 59);
    await _fillAsync(conn, origin, [], [], unknown: [repeated]);
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics: null);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);

    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      Unknown = [repeated, fresh],
    });

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
        && e.Message.Contains("1 newly unknown there", StringComparison.Ordinal)
        && e.Message.Contains("1 answered unknown again", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("an answer that only repeats earlier unknown answers is not an answer with nothing in it");
  }
}
