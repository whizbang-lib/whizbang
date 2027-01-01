// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994: received history stored before events carried their origin stream version is given it through the
/// origin-position fill. The origin answers the version it appended each asked event at; the asker's walk names its
/// received events that hold a commit sequence and no version; the fill writes the answered versions where the event
/// holds none. Nothing is asked or written while stream order rule 1 is in force, and the fill declares no rewind: the
/// received-stream re-sequence does, capped per pass.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1204_ReceivedHistoryIsGivenItsOriginStreamVersion.sql</code-under-test>
public partial class OriginPositionFillSqlTests {
  [Test]
  public async Task Answer_CarriesTheVersionTheOriginAppendedTheEventAt_ForAnEventItWroteAndHoldsAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var own = await _seedAsync(conn, origin: null, originSequence: null, minutesAgo: 5, stream: stream, version: 7);
    var received = await _seedAsync(conn, TrackedGuid.New().Value, 3, minutesAgo: 5);
    var never = TrackedGuid.New().Value;

    var lookups = (await _store().PositionsOfAsync([own, received, never], CancellationToken.None)).ToDictionary(l => l.EventId);

    await Assert.That(lookups[own].State).IsEqualTo("positioned");
    await Assert.That(lookups[own].StreamVersion).IsEqualTo(7L).Because("the version this service appended it at in its stream");
    await Assert.That(lookups[received].StreamVersion).IsNull().Because("an event this service received is not its to place");
    await Assert.That(lookups[never].StreamVersion).IsNull();
  }

  [Test]
  public async Task Ask_NamesTheReceivedEventsThatHoldASequenceAndNoVersion_InTheOriginsOrder_AndAdvancesPastWhatItReadAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var third = await _seedAsync(conn, origin, 30, minutesAgo: 9);
    var first = await _seedAsync(conn, origin, 10, minutesAgo: 8);
    var versioned = await _seedAsync(conn, origin, 20, minutesAgo: 7);
    await _versionAsync(conn, versioned, 2);
    var fourth = await _seedAsync(conn, origin, 40, minutesAgo: 6);
    _ = await _seedAsync(conn, origin, null, minutesAgo: 5);

    var firstBatch = await _store().AskVersionsAsync(2, 10, _t0, CancellationToken.None);
    var afterFirst = await _walkAsync(conn, origin);
    var secondBatch = await _store().AskVersionsAsync(2, 10, _t0, CancellationToken.None);
    var afterSecond = await _walkAsync(conn, origin);
    var nothingLeft = await _store().AskVersionsAsync(2, 10, _t0, CancellationToken.None);

    await Assert.That(firstBatch!.OriginServiceId).IsEqualTo(origin);
    await Assert.That(firstBatch.EventIds).IsEquivalentTo([first, third], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("in the origin's commit order, reading past the event that already holds a version");
    await Assert.That(afterFirst).IsEqualTo((30L, 2L));
    await Assert.That(secondBatch!.EventIds).IsEquivalentTo([fourth])
      .Because("an event with no commit sequence is asked by the position fill, whose answer carries its version too");
    await Assert.That(afterSecond).IsEqualTo((40L, 3L));
    await Assert.That(nothingLeft).IsNull().Because("the walk follows the origin's lane and never starts over");
  }

  [Test]
  public async Task Ask_WhileRuleOneIsInForce_AsksNothingAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _seedAsync(conn, origin, 10, minutesAgo: 8);

    var ask = await _store().AskVersionsAsync(10, 10, _t0, CancellationToken.None);

    await Assert.That(ask).IsNull().Because("a version decides nothing under rule 1, and nothing changes before every instance has reached rule 2");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_origin_version_walk")).IsEqualTo(0L);
  }

  [Test]
  public async Task Ask_TakesTheOriginAskedLongestAgo_AndReadsNoMoreThanItsBoundAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var (a, b) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var a1 = await _seedAsync(conn, a, 10, minutesAgo: 9);
    var a2 = await _seedAsync(conn, a, 20, minutesAgo: 8);
    var b1 = await _seedAsync(conn, b, 10, minutesAgo: 7);
    var versionedFirst = await _seedAsync(conn, b, 5, minutesAgo: 6);
    await _versionAsync(conn, versionedFirst, 1);

    var one = await _store().AskVersionsAsync(1, 1, _t0, CancellationToken.None);
    var two = await _store().AskVersionsAsync(1, 1, _t0.AddMinutes(1), CancellationToken.None);
    var three = await _store().AskVersionsAsync(1, 1, _t0.AddMinutes(2), CancellationToken.None);
    var four = await _store().AskVersionsAsync(1, 1, _t0.AddMinutes(3), CancellationToken.None);

    var askedOrigins = new[] { one, two, three, four }.Select(x => x?.OriginServiceId).ToArray();
    await Assert.That(new[] { one, two, three, four }.Where(x => x is not null).SelectMany(x => x!.EventIds))
      .IsEquivalentTo([a1, a2, b1]).Because("each origin's events are asked, one per call");
    await Assert.That(new[] { one, two, three, four }.Count(x => x is { EventIds.Count: 0 })).IsEqualTo(1)
      .Because("one call read only the versioned row its bound of one allowed, and asked nothing; the lane is not read "
        + "through, so it answers an empty batch rather than none (#3084)");
    await Assert.That(askedOrigins.Where(o => o is not null).Distinct().Count()).IsEqualTo(2)
      .Because("the origin asked longest ago is taken next, so neither starves the other");
  }

  [Test]
  public async Task Ask_WithNothingAfterAnyWalksPosition_WritesNoWalk_UntilANewlyReceivedEventIsAskedAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var first = await _seedAsync(conn, origin, 10, minutesAgo: 9);
    _ = await _store().AskVersionsAsync(10, 10, _t0, CancellationToken.None);
    var caughtUp = await _walkRowAsync(conn, origin);

    var idle = await _store().AskVersionsAsync(10, 10, _t0.AddMinutes(1), CancellationToken.None);
    var afterIdle = await _walkRowAsync(conn, origin);
    var later = await _seedAsync(conn, origin, 20, minutesAgo: 1);
    var woken = await _store().AskVersionsAsync(10, 10, _t0.AddMinutes(2), CancellationToken.None);

    await Assert.That(caughtUp).IsEqualTo((10L, 1L, _t0)).Because($"the first ask named {first} and moved past it");
    await Assert.That(idle).IsNull();
    await Assert.That(afterIdle).IsEqualTo(caughtUp)
      .Because("an ask with nothing after the walk's position reads one index probe and writes nothing: a repeated write is a lap without progress");
    await Assert.That(woken).IsNotNull();
    await Assert.That(woken!.EventIds).IsEquivalentTo([later]).Because("an event received after the walk's position is asked at the next ask");
  }

  [Test]
  public async Task Ask_PassesAnOriginWithNothingAfterItsPosition_SoAnotherOriginsNewEventIsAskedAtOnceAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var (a, b) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    _ = await _seedAsync(conn, a, 10, minutesAgo: 9);
    _ = await _seedAsync(conn, b, 10, minutesAgo: 8);
    var firstAsked = (await _store().AskVersionsAsync(1, 1, _t0, CancellationToken.None))!.OriginServiceId;
    var lastAsked = (await _store().AskVersionsAsync(1, 1, _t0.AddMinutes(1), CancellationToken.None))!.OriginServiceId;
    var fresh = await _seedAsync(conn, lastAsked, 20, minutesAgo: 1);

    var next = await _store().AskVersionsAsync(1, 1, _t0.AddMinutes(2), CancellationToken.None);

    Guid[] asked = [firstAsked, lastAsked];
    await Assert.That(asked).IsEquivalentTo([a, b]);
    await Assert.That(next).IsNotNull()
      .Because("the origin asked longest ago has nothing after its position, so it is passed, not taken for an empty ask");
    await Assert.That(next!.OriginServiceId).IsEqualTo(lastAsked);
    await Assert.That(next.EventIds).IsEquivalentTo([fresh]);
  }

  [Test]
  public async Task Fill_WritesTheAnsweredVersion_OnlyWhereTheEventIsHeldFromThatOriginAndHoldsNoneAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var (origin, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var held = await _seedAsync(conn, origin, 10, minutesAgo: 9);
    var alreadyVersioned = await _seedAsync(conn, origin, 20, minutesAgo: 8);
    await _versionAsync(conn, alreadyVersioned, 2);
    var ofAnother = await _seedAsync(conn, other, 30, minutesAgo: 7);
    var local = await _seedAsync(conn, origin: null, originSequence: null, minutesAgo: 6);

    var filled = await _fillVersionsAsync(conn, origin, (held, 1), (alreadyVersioned, 99), (ofAnother, 5), (local, 6), (TrackedGuid.New().Value, 7));
    var zeroIsNoVersion = await _fillVersionsAsync(conn, other, (ofAnother, 0));

    await Assert.That(filled).IsEqualTo(1);
    await Assert.That(zeroIsNoVersion).IsEqualTo(0);
    await Assert.That(await _storedVersionAsync(conn, held)).IsEqualTo(1L);
    await Assert.That(await _storedVersionAsync(conn, alreadyVersioned)).IsEqualTo(2L).Because("a version is never overwritten");
    await Assert.That(await _storedVersionAsync(conn, ofAnother)).IsNull().Because("only the answering origin's events are filled");
    await Assert.That(await _storedVersionAsync(conn, local)).IsNull();
    await Assert.That(async () => await _executeNonQueryAsync(conn,
        "SELECT wh_fill_origin_stream_versions(@o, ARRAY[@e]::uuid[], ARRAY[]::bigint[])", ("o", origin), ("e", held)))
      .Throws<PostgresException>().Because("the ids and the versions pair by position");
  }

  [Test]
  public async Task Fill_WhileRuleOneIsInForce_WritesNothingAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var held = await _seedAsync(conn, origin, 10, minutesAgo: 9);

    var filled = await _fillVersionsAsync(conn, origin, (held, 1));

    await Assert.That(filled).IsEqualTo(0);
    await Assert.That(await _storedVersionAsync(conn, held)).IsNull();
  }

  /// <summary>
  /// The reported shape, end to end on the asker: a stream received before events carried their version, stored with its
  /// update before its creating event. The origin's answer gives both their versions; the fill writes them and rewinds
  /// nothing; the scheduled re-sequence then stores the stream in version order and rewinds the perspective that read it.
  /// </summary>
  [Test]
  public async Task Fill_DeclaresNoRewind_TheResequenceDoesAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var update = await _seedAsync(conn, origin, 298_355, minutesAgo: 9, stream: stream, version: 47);
    var created = await _seedAsync(conn, origin, 306_060, minutesAgo: 8, stream: stream, version: 98);
    await _readsBothTypesAsync(conn, READS_ALL);
    await _cursorAsync(conn, stream, READS_ALL, created);

    var result = await _store().FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [
        new OriginPosition(created, 306_060) { StreamVersion = 1 },
        new OriginPosition(update, 298_355) { StreamVersion = 49 },
      ],
    }, _t0, CancellationToken.None);
    var flagAfterTheFill = await _cursorFlagAsync(conn, stream, READS_ALL);
    var resequenced = await new PostgresReceivedStreamResequencer(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync)
      .ResequenceAsync(new ReceivedStreamResequenceRequest { RequestedBy = "maintenance", Reason = "origin stream versions filled (#2994)" });

    await Assert.That(result.StreamVersionsFilled).IsEqualTo(2);
    await Assert.That(result.Filled).IsEqualTo(0).Because("both events already held their commit sequence");
    await Assert.That(result.PerspectivesRewound).IsEqualTo(0);
    await Assert.That(flagAfterTheFill).IsEqualTo(0).Because("the fill declares no rewind");
    await Assert.That(resequenced.Resequenced.Select(s => s.StreamId)).IsEquivalentTo([stream]);
    await Assert.That(await _streamOrderAsync(conn, stream)).IsEquivalentTo([created, update], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the creating event, origin version 1, is stored before the update at version 49");
    await Assert.That(await _cursorFlagAsync(conn, stream, READS_ALL)).IsEqualTo(32).Because("and the perspective that read the stream is rewound");
  }

  [Test]
  public async Task Step_AsksForStreamVersions_WithinItsOwnBudget_AndTheAnswerFillsThemAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    for (var i = 1; i <= 5; i++) {
      _ = await _seedAsync(conn, origin, i * 10, minutesAgo: 60 - i);
    }
    var unaudited = TrackedGuid.New().Value;
    _ = await _seedAsync(conn, unaudited, 10, minutesAgo: 1);
    var transport = new IntegrityWireTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var requested = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_stream_versions_requested", requested));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    var options = new StreamIntegrityOptions { OriginPositionFill = { BatchSize = 2, StreamVersionBatchesPerCycle = 2 } };
    await using var services = _services(options, transport, tracker, metrics);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    var cycle = await step.FillAsync(services, CancellationToken.None);
    var off = await step.FillAsync(
      _services(new StreamIntegrityOptions { OriginPositionFill = { StreamVersionBatchesPerCycle = 0 } }, transport, tracker, metrics),
      CancellationToken.None);

    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(4L)
      .Because("two batches, the version asks' own budget, both of the audited origin: the origin nothing audits has no request "
        + "address, so it is not asked at all (#3084)");
    await Assert.That(cycle.Requested).IsEqualTo(0L).Because("no position is missing, so the positions' budget asked nothing");
    await Assert.That(off.StreamVersionsRequested).IsEqualTo(0L).Because("a budget of zero asks for none");
    var sent = transport.Published.Where(p => p.EnvelopeType?.Contains(nameof(RequestOriginPositions), StringComparison.Ordinal) == true).ToList();
    await Assert.That(sent.Count).IsEqualTo(2);
    await Assert.That(sent.All(p => p.Destination.Address == "origin.requests")).IsTrue();
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message.Contains("for the stream versions of 2 received event(s)", StringComparison.Ordinal))).IsEqualTo(2);
    await Assert.That(logger.Entries.Any(e => e.Message.Contains(unaudited.ToString(), StringComparison.Ordinal))).IsTrue()
      .Because("the origin nothing audits is named, once");
    listener.RecordObservableInstruments();
    await Assert.That(requested.Sum()).IsEqualTo(4L);

    // The next cycle takes the audited origin's remaining event, and asks nothing of the other. A host that registers no
    // metrics asks all the same.
    var next = await step.FillAsync(
      _services(new StreamIntegrityOptions { OriginPositionFill = { BatchSize = 5, StreamVersionBatchesPerCycle = 2 } }, transport, tracker, metrics: null),
      CancellationToken.None);
    await Assert.That(next.StreamVersionsRequested).IsEqualTo(1L);
    listener.RecordObservableInstruments();
    await Assert.That(requested.Max()).IsEqualTo(4L).Because("the cycle without metrics counted nothing");
  }

  [Test]
  public async Task AnswerReceptor_FillsTheVersionsAnAnswerCarries_CountsAndLogsThemAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var held = await _seedAsync(conn, origin, 10, minutesAgo: 9);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var filled = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.origin_stream_versions_filled", filled));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics);
    var logger = new AnswerLogger();
    var receptor = new Whizbang.Data.EFCore.Postgres.OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);

    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      Positions = [new OriginPosition(held, 10) { StreamVersion = 4 }],
    });
    // An origin of an earlier release answers the position alone.
    await receptor.HandleAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new OriginPosition(held, 10)] });

    await Assert.That(await _storedVersionAsync(conn, held)).IsEqualTo(4L);
    listener.RecordObservableInstruments();
    await Assert.That(filled.Sum()).IsEqualTo(1L);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message.StartsWith("Gave 1 received event(s) the origin stream version 'origin-svc'", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("one line for the answer that carried a version, none for the one that carried none");
  }

  /// <summary>
  /// Either service can be upgraded first. An origin of an earlier release answers a version ask with positions and no
  /// versions, and does not say it answers them: its walk is set back to the first event asked and held for the fill's
  /// lap pause, so the same history is asked again until the origin is upgraded. An origin of this release that answers
  /// an event without a version no longer holds it, and the walk moves on.
  /// </summary>
  [Test]
  public async Task AnAnswerFromAnOriginOfAnEarlierRelease_SetsTheWalkBack_AndWaits_SoItsHistoryIsAskedAgainAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var first = await _seedAsync(conn, origin, 10, minutesAgo: 9);
    var second = await _seedAsync(conn, origin, 20, minutesAgo: 8);
    // A host that registers no integrity options: the fill's defaults, a lap pause of 30 minutes.
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(_t0))
      .BuildServiceProvider();
    var clock = services.GetRequiredService<TimeProvider>().GetUtcNow();
    var logger = new AnswerLogger();
    var receptor = new Whizbang.Data.EFCore.Postgres.OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);
    OriginPositionsAnswer earlierRelease = new() {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      Positions = [new OriginPosition(first, 10), new OriginPosition(second, 20)],
    };

    // A position answer that arrives before the walk has asked the origin changes nothing.
    await receptor.HandleAsync(earlierRelease);
    var beforeAnyAsk = logger.Entries.Count(e => e.Message.Contains("answers no origin stream versions", StringComparison.Ordinal));
    var asked = await _store().AskVersionsAsync(10, 10, clock, CancellationToken.None);
    await receptor.HandleAsync(earlierRelease);
    var whileWaiting = await _store().AskVersionsAsync(10, 10, clock.AddMinutes(29), CancellationToken.None);
    var askedAgain = await _store().AskVersionsAsync(10, 10, clock.AddMinutes(30), CancellationToken.None);
    // The origin, upgraded, answers one version and says the other event is one it no longer holds.
    await receptor.HandleAsync(earlierRelease with {
      AnswersStreamVersions = true,
      Positions = [new OriginPosition(first, 10) { StreamVersion = 3 }, new OriginPosition(second, 20)],
    });
    var afterTheUpgrade = await _store().AskVersionsAsync(10, 10, clock.AddHours(2), CancellationToken.None);

    await Assert.That(beforeAnyAsk).IsEqualTo(0);
    await Assert.That(asked!.EventIds).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(whileWaiting).IsNull().Because("the origin is not asked again before the lap pause has passed");
    await Assert.That(askedAgain!.EventIds).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the walk went back to the first event the earlier release could not answer");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message.StartsWith("'origin-svc'", StringComparison.Ordinal)
      && e.Message.Contains("runs a release that answers no origin stream versions", StringComparison.Ordinal))).IsEqualTo(1);
    await Assert.That(await _storedVersionAsync(conn, first)).IsEqualTo(3L);
    await Assert.That(afterTheUpgrade).IsNull()
      .Because("an origin of this release that answers no version no longer holds the event, so the walk moves on");
  }

  /// <summary>
  /// #3084: a batch that read only events already given their version has nothing to ask, but the lane is not read
  /// through: the cycle goes on to the next batch within its budget instead of ending the pass.
  /// </summary>
  [Test]
  public async Task StreamVersions_ABatchOfOnlyVersionedRows_DoesNotEndThePassAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    for (var i = 1; i <= 4; i++) {
      var id = await _seedAsync(conn, origin, i * 10, minutesAgo: 60 - i);
      if (i <= 2) {
        await _versionAsync(conn, id, i);
      }
    }
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    var options = new StreamIntegrityOptions {
      OriginPositionFill = { BatchSize = 2, MaxRowsReadPerBatch = 2, StreamVersionBatchesPerCycle = 2 },
    };
    await using var services = _services(options, new IntegrityWireTransport(), tracker, metrics: null);

    var cycle = await new OriginPositionFillStep(new ListLogger()).FillAsync(services, CancellationToken.None);

    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(2L)
      .Because("the first batch read two versioned events and asked nothing; the second asked the two that lack a version");
  }

  /// <summary>
  /// #3084: an origin this service holds events from but has no request address for is not asked, so it is not counted as
  /// asked; it is named once, not once a cycle.
  /// </summary>
  [Test]
  public async Task StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var unreachable = TrackedGuid.New().Value;
    for (var i = 1; i <= 3; i++) {
      _ = await _seedAsync(conn, unreachable, i * 10, minutesAgo: 60 - i);
    }
    var options = new StreamIntegrityOptions { OriginPositionFill = { BatchSize = 2, StreamVersionBatchesPerCycle = 2 } };
    await using var services = _services(options, new IntegrityWireTransport(), new IntegrityGapTracker(), metrics: null);
    var logger = new ListLogger();
    var step = new OriginPositionFillStep(logger);

    _ = await step.FillAsync(services, CancellationToken.None);
    _ = await step.FillAsync(services, CancellationToken.None);

    await Assert.That(await _scalarAsync(conn,
      $"SELECT COALESCE((SELECT asked FROM wh_origin_version_walk WHERE origin_service_id = '{unreachable}'), 0)")).IsEqualTo(0L)
      .Because("nothing was sent to it, so nothing is counted as asked");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(unreachable.ToString(), StringComparison.Ordinal)
      && e.Message.Contains("no request address", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("it is named once, not once a cycle");
  }

  private static Task _ruleTwoAsync(NpgsqlConnection conn) => _executeNonQueryAsync(conn,
    "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer')");

  private static Task _versionAsync(NpgsqlConnection conn, Guid eventId, long version) => _executeNonQueryAsync(conn,
    "UPDATE wh_event_store SET origin_stream_version = @v WHERE event_id = @e", ("v", version), ("e", eventId));

  private static async Task<long?> _storedVersionAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = new NpgsqlCommand("SELECT origin_stream_version FROM wh_event_store WHERE event_id = @e", conn);
    cmd.Parameters.AddWithValue("e", eventId);
    return await cmd.ExecuteScalarAsync() is long version ? version : null;
  }

  private static async Task<(long After, long Asked)> _walkAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = new NpgsqlCommand("SELECT after_sequence, asked FROM wh_origin_version_walk WHERE origin_service_id = @o", conn);
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<(long After, long Asked, DateTimeOffset? UpdatedAt)> _walkRowAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = new NpgsqlCommand(
      "SELECT after_sequence, asked, updated_at FROM wh_origin_version_walk WHERE origin_service_id = @o", conn);
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2));
  }

  private static async Task<int> _fillVersionsAsync(NpgsqlConnection conn, Guid origin, params (Guid Id, long Version)[] versions) {
    await using var cmd = new NpgsqlCommand("SELECT wh_fill_origin_stream_versions(@o, @e, @v)", conn);
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = versions.Select(v => v.Id).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = versions.Select(v => v.Version).ToArray() });
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<int> _cursorFlagAsync(NpgsqlConnection conn, Guid stream, string perspective) {
    await using var cmd = new NpgsqlCommand("SELECT status & 32 FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", conn);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("p", perspective);
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<Guid[]> _streamOrderAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = new NpgsqlCommand("SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version", conn);
    cmd.Parameters.AddWithValue("s", stream);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return [.. ids];
  }

  private static async Task _executeNonQueryAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
