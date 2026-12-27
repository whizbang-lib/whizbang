// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3345: the events of a sealed epoch's surplus whose whole stream the origin purged. The origin proves from its own records
/// that a purge covered an event and that it no longer counts it, or says nothing; the consumer excludes the proven ones by
/// rule, once each, and never more of a bucket than it holds over the origin's count.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1720_AnOriginProvesWhatAPurgeOfAWholeStreamCovered.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1721_ASurplusTheOriginPurgedIsExcludedByRule.sql</code-under-test>
public partial class OriginPositionFillSqlTests {
  // ── the origin's proof ──

  /// <summary>
  /// An event is proven purged only when its stream carries a whole-stream purge marker, the events the origin holds next
  /// after its position and next before it were stored the margin before that purge, the position itself is empty, the stream is not archived, and
  /// nothing says the origin still counts the event.
  /// </summary>
  [Test]
  [Arguments("covered", true)]
  [Arguments("covered-and-written-again", true)]
  [Arguments("no-marker", false)]
  [Arguments("a-perspectives-marker", false)]
  [Arguments("next-event-inside-the-margin", false)]
  [Arguments("next-event-after-the-purge", false)]
  [Arguments("no-later-event", false)]
  [Arguments("the-one-before-stored-after-the-purge", false)]
  [Arguments("position-held-under-another-id", false)]
  [Arguments("stream-archived-here", false)]
  [Arguments("stream-archived-to-an-object", false)]
  [Arguments("a-purge-that-kept-positions", false)]
  [Arguments("digest-carried", false)]
  [Arguments("digest-carried-detail-rolled-off", false)]
  public async Task PurgedOf_ProvesOnlyAnEventThePurgeCovered_ThatTheOriginNoLongerCountsAsync(string shape, bool proven) {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    // An event restored from an archive that kept its time and not its position is stamped anew, after events stored later
    // than it was: the event after the asked position is then old, while the one before was stored after the purge.
    _ = await _seedAsync(conn, null, null, minutesAgo: shape == "the-one-before-stored-after-the-purge" ? -1 : 601);
    var gone = await _seedAsync(conn, null, null, minutesAgo: 600, stream: stream);
    var position = await _scalarLongAsync(conn, $"SELECT commit_sequence FROM wh_event_store WHERE event_id = '{gone}'");
    if (shape != "position-held-under-another-id") {
      await _execWithAsync(conn, "DELETE FROM wh_event_store WHERE event_id = @e", ("e", gone));
    }
    if (shape != "no-later-event") {
      _ = await _seedAsync(conn, null, null, minutesAgo: shape switch { "next-event-inside-the-margin" => 59, "next-event-after-the-purge" => -1, _ => 61 });
    }
    if (shape != "no-marker") {
      await _execWithAsync(conn, "INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@s, @p, NOW())",
        ("s", stream), ("p", shape == "a-perspectives-marker" ? "Some+Projection" : "*"));
    }
    await _alsoAsync(conn, shape, stream);
    var asked = shape == "position-held-under-another-id" ? TrackedGuid.New().Value : gone;

    var purged = await _store().PurgedOfAsync([new HeldPosition(asked, stream, position)], TimeSpan.FromHours(1), CancellationToken.None);

    await Assert.That(purged).IsEquivalentTo(proven ? new[] { asked } : []).Because(shape);
  }

  [Test]
  public async Task PurgedOf_NothingAsked_AnswersNothingAsync() =>
    await Assert.That(await _store().PurgedOfAsync([], TimeSpan.FromHours(1), CancellationToken.None)).IsEmpty();

  private static Task _alsoAsync(NpgsqlConnection conn, string shape, Guid stream) {
    var sql = shape switch {
      "covered-and-written-again" => """
        INSERT INTO wh_stream_digests (origin_service_id, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, carried_count)
        VALUES ('00000000-0000-0000-0000-000000000000', 'T', @s, 1, 1, 1, NOW(), 0)
        """,
      "digest-carried" => """
        INSERT INTO wh_stream_digests (origin_service_id, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, carried_count)
        VALUES ('00000000-0000-0000-0000-000000000000', 'T', @s, 1, 1, 1, NOW(), 1)
        """,
      "digest-carried-detail-rolled-off" => """
        INSERT INTO wh_stream_digests (origin_service_id, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, carried_count)
        VALUES ('00000000-0000-0000-0000-000000000000', 'T', @s, 1, 1, 1, NOW(), NULL)
        """,
      "stream-archived-here" => """
        INSERT INTO wh_event_archive (event_id, stream_id, event_type, version) VALUES (gen_random_uuid(), @s, 'T', 2)
        """,
      "stream-archived-to-an-object" => """
        INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) VALUES (@s, 'T', NOW(), NOW(), 1);
        INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation)
        VALUES (@s, 1, 1, 1, 'l', 1, 'h', 0)
        """,
      "a-purge-that-kept-positions" => """
        INSERT INTO wh_purged_event_positions (event_id, stream_id, commit_sequence, event_type, purged_at) VALUES (gen_random_uuid(), @s, 1, 'T', NOW())
        """,
      _ => "SELECT @s",
    };
    return _execWithAsync(conn, sql, ("s", stream));
  }

  // ── the consumer's rule ──

  [Test]
  public async Task ExcludePurged_ExcludesTheNamedLostOnes_ByRule_OnceAndNeverAgainAfterAnUnexcludeAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var purged = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var lost = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    var held = await _seedAsync(conn, origin, 27, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 100);
    _ = await _answerSurplusAsync(conn, origin, [held], [purged, lost], _surplusNow);

    var store = _store();
    var anotherOrigins = await store.ExcludePurgedSurplusAsync(TrackedGuid.New(), [purged], "consumer-svc", _surplusNow, CancellationToken.None);
    var first = await store.ExcludePurgedSurplusAsync(origin, [purged, held, TrackedGuid.New()], "consumer-svc", _surplusNow, CancellationToken.None);
    var repeated = await store.ExcludePurgedSurplusAsync(origin, [purged], "consumer-svc", _surplusNow, CancellationToken.None);

    await Assert.That(anotherOrigins).IsEqualTo(0);
    await Assert.That(first).IsEqualTo(1).Because("only the event the origin answered it does not hold, and proved purged");
    await Assert.That(repeated).IsEqualTo(0).Because("a repeated or late answer changes nothing");
    await Assert.That(await _markAsync(conn, purged)).IsEqualTo("4|integrity (by rule)|True");
    await Assert.That(await _scalarLongAsync(conn, "SELECT count(*) FROM wh_integrity_exclusion_log WHERE action = 'exclude'")).IsEqualTo(1L);
    await Assert.That(await _scalarLongAsync(conn, "SELECT unknown_count FROM wh_integrity_exclusion_origins")).IsEqualTo(1L)
      .Because("the origin does not hold it and nothing shows it counts it");
    await Assert.That(await _factOfAsync(conn, origin)).IsEqualTo(1L).Because("the event with no purge evidence still waits for an operator");
    await Assert.That(await _scalarLongAsync(conn, "SELECT held_count::bigint FROM wh_origin_surplus_buckets")).IsEqualTo(2L);

    // The operator puts it back; the audit finds it again, the origin gives the same answer, and it stays.
    await _execWithAsync(conn, "SELECT count(*) FROM wh_integrity_unexclude(@e, 'counted after all', 'operator', NULL, @now)",
      ("e", new[] { purged }), ("now", _surplusNow));
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 3, maxEvents: 100);
    _ = await _answerSurplusAsync(conn, origin, [], [purged], _surplusNow);
    var afterUnexclude = await store.ExcludePurgedSurplusAsync(origin, [purged], "consumer-svc", _surplusNow, CancellationToken.None);

    await Assert.That(afterUnexclude).IsEqualTo(0).Because("the rule decides an event once; an operator's decision stands");
    await Assert.That(await _markAsync(conn, purged)).IsNull();
    await Assert.That(await _factOfAsync(conn, origin)).IsEqualTo(2L).Because("it waits for the operator who put it back");
  }

  /// <summary>
  /// The origin still counts something it called purged when it names more of a bucket than the bucket holds over its count:
  /// excluding them all would leave the epoch short, and nothing says which, so none is excluded.
  /// </summary>
  [Test]
  public async Task ExcludePurged_MoreThanTheBucketsSurplus_ExcludesNoneOfThatBucketAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var a = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var b = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 1, heldCount: 2, maxEvents: 100);
    _ = await _answerSurplusAsync(conn, origin, [], [a, b], _surplusNow);

    var both = await _store().ExcludePurgedSurplusAsync(origin, [a, b], "consumer-svc", _surplusNow, CancellationToken.None);
    var one = await _store().ExcludePurgedSurplusAsync(origin, [a], "consumer-svc", _surplusNow, CancellationToken.None);
    var then = await _store().ExcludePurgedSurplusAsync(origin, [b], "consumer-svc", _surplusNow, CancellationToken.None);

    await Assert.That((both, one, then)).IsEqualTo((0, 1, 0))
      .Because("the bucket holds one event over the origin's count, so one leaves it at the most, across answers too");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Fill_AnAnswerNamingPurgedEvents_ExcludesThemWhileTheRuleIsOn_CountsThem_AndWarnsOfTheRestAsync(bool enabled) {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var purged = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    var lost = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 0, heldCount: 2, maxEvents: 100);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var counted = new List<long>();
    using var listener = _listen(meters, ("whizbang.stream_integrity.purged_surplus_excluded", counted));
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    var options = new StreamIntegrityOptions();
    options.OriginPositionFill.ExcludePurgedSurplus = enabled;
    await using var services = _services(options, null, null, metrics);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);
    var answer = new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      Unknown = [purged, lost],
      Purged = [purged],
      IntegrityLevel = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
    };

    await receptor.HandleAsync(answer);
    await receptor.HandleAsync(answer with { Unknown = [purged] });
    listener.RecordObservableInstruments();

    await Assert.That(await _markAsync(conn, purged)).IsEqualTo(enabled ? "4|integrity (by rule)|True" : null);
    await Assert.That(await _markAsync(conn, lost)).IsNull();
    await Assert.That(await _factOfAsync(conn, origin)).IsEqualTo(enabled ? 1L : 2L);
    await Assert.That(counted.Sum()).IsEqualTo(enabled ? 1L : 0L);
    await Assert.That(logger.Entries.Count(e => e.Message.Contains("#3345", StringComparison.Ordinal))).IsEqualTo(enabled ? 1 : 0);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning
        && e.Message.StartsWith((enabled ? "1" : "2") + " event(s) this service holds at positions", StringComparison.Ordinal)))
      .IsTrue().Because("only what is left for an operator is warned of");
  }

  [Test]
  public async Task Fill_PurgedEventsOfAnOriginThatSendsNoName_AreCountedUnderItsIdAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var purged = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 0, heldCount: 1, maxEvents: 100);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var origins = new List<string>();
    using var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()
            && instrument.Name == "whizbang.stream_integrity.purged_surplus_excluded") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, _, tags, _) => {
      foreach (var tag in tags) {
        origins.Add($"{tag.Key}={tag.Value}");
      }
    });
    listener.Start();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    await using var services = _services(new StreamIntegrityOptions(), null, null, metrics);
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), new AnswerLogger());

    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Unknown = [purged],
      Purged = [purged],
      IntegrityLevel = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
    });
    listener.RecordObservableInstruments();

    await Assert.That(origins).IsEquivalentTo([$"origin={origin}"]);
  }

  /// <summary>
  /// 1721's reversal: a purged event's mark becomes one of an event unknown to the origin, still excluded and counted so, and
  /// the rule and its record go.
  /// </summary>
  [Test]
  public async Task ReversingTheRule_KeepsItsExclusions_AsEventsUnknownToTheOriginAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var purged = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 0, heldCount: 1, maxEvents: 100);
    _ = await _answerSurplusAsync(conn, origin, [], [purged], _surplusNow);
    _ = await _store().ExcludePurgedSurplusAsync(origin, [purged], "consumer-svc", _surplusNow, CancellationToken.None);
    var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres.MigrationReversals.1721_ASurplusTheOriginPurgedIsExcludedByRule.down.sql")!;
    using var reader = new StreamReader(stream);

    await _execWithAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
    await _execWithAsync(conn, "SELECT _wh_integrity_exclusion_recount(ARRAY[@o]::uuid[], @now)", ("o", origin), ("now", _surplusNow));

    await Assert.That(await _markAsync(conn, purged)).IsEqualTo("2|integrity (by rule)|True");
    await Assert.That(await _scalarLongAsync(conn, "SELECT unknown_count FROM wh_integrity_exclusion_origins")).IsEqualTo(1L);
    await Assert.That(await _scalarLongAsync(conn, "SELECT count(*) FROM pg_class WHERE relname = 'wh_origin_purge_exclusions'")).IsEqualTo(0L);
  }

  [Test]
  public async Task Step_ASurplusAsk_SaysWhereItsEventsAreHeldAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    var stream = TrackedGuid.New().Value;
    var a = await _seedAsync(conn, origin, 21, minutesAgo: 60, stream: stream);
    _ = await _recordSurplusAsync(conn, origin, 20, 30, originCount: 0, heldCount: 1, maxEvents: 100);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    _ = await new Whizbang.Data.Postgres.OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    await Assert.That(_request(transport.Published.Single()).HeldPositions).IsEquivalentTo([new HeldPosition(a, stream, 21)]);
  }

  private static async Task<string?> _markAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_state, marked_by, reason LIKE '%#3345%' FROM wh_integrity_exclusions WHERE event_id = @e";
    cmd.Parameters.AddWithValue("e", eventId);
    await using var reader = await cmd.ExecuteReaderAsync();
    return await reader.ReadAsync() ? $"{reader.GetInt16(0)}|{reader.GetString(1)}|{reader.GetBoolean(2)}" : null;
  }
}
