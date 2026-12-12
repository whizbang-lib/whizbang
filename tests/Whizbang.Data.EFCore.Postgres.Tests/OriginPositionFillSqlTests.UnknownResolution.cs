// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2818: an event its origin answers unknown (the origin never stored an event with that id) was asked again once a day
/// and nothing ever resolved it, so it kept its window undecided and held the seal below it. Events stored under an id
/// other than the one their origin stored are such phantoms, and once the real events arrived through repair a consumer
/// held both copies. At <c>UnknownAnswersBeforeResolution</c> unknown answers the event is resolved: excluded from
/// integrity by rule when its stream holds the origin's copy of it (a positioned event of the same origin and type with
/// the same body), and otherwise reported for an operator's exclusion.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
public partial class OriginPositionFillSqlTests {
  private const int EXCLUDED_FLAG = 256;

  private static async Task<int> _flagsAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(flags, 0) FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string?> _markedByAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT marked_by FROM wh_integrity_exclusions WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return (string?)await cmd.ExecuteScalarAsync();
  }

  private static async Task _bodyAsync(NpgsqlConnection conn, Guid eventId, string json) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE wh_event_body SET event_data = @b::jsonb WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("b", json);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>A phantom (held without a position, answered unknown once) and its stream.</summary>
  private static async Task<(Guid Phantom, Guid Stream)> _phantomAsync(NpgsqlConnection conn, Guid origin) {
    var stream = TrackedGuid.New().Value;
    var phantom = await _seedAsync(conn, origin, null, minutesAgo: 30, stream: stream, version: 1);
    await _bodyAsync(conn, phantom, """{"amount": 7, "note": "x"}""");
    await _fillAsync(conn, origin, [], [], unknown: [phantom]);
    return (phantom, stream);
  }

  [Test]
  public async Task AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync() {
    // The scenario #2818 was found in: the phantom, then the origin's copy of the same event, which arrived through repair.
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (phantom, stream) = await _phantomAsync(conn, origin);
    var copy = await _seedAsync(conn, origin, 4_200, minutesAgo: 10, stream: stream, version: 2);
    await _bodyAsync(conn, copy, """{"note": "x", "amount": 7}""");
    var store = _store();

    var second = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0, CancellationToken.None);
    var third = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0, CancellationToken.None);

    await Assert.That(second).IsEmpty().Because("two unknown answers are below the bound of three");
    await Assert.That(third).IsEquivalentTo([new OriginPositionUnknownResolution(phantom, Excluded: true)]);
    await Assert.That(await _flagsAsync(conn, phantom) & EXCLUDED_FLAG).IsEqualTo(EXCLUDED_FLAG)
      .Because("the phantom is excluded through the operator's mechanism, so its window decides without it");
    await Assert.That(await _markedByAsync(conn, phantom)).IsNotNull();
    await Assert.That(await _flagsAsync(conn, copy) & EXCLUDED_FLAG).IsEqualTo(0).Because("the origin's copy is compared as ever");
  }

  [Test]
  [Arguments("other body")]
  [Arguments("other type")]
  [Arguments("copy unpositioned")]
  [Arguments("copy of another origin")]
  [Arguments("copy in another stream")]
  [Arguments("no copy")]
  public async Task AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync(string variant) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (phantom, stream) = await _phantomAsync(conn, origin);
    if (variant != "no copy") {
      var copy = await _seedAsync(conn,
        variant == "copy of another origin" ? TrackedGuid.New().Value : origin,
        variant == "copy unpositioned" ? null : 4_200, minutesAgo: 10,
        stream: variant == "copy in another stream" ? TrackedGuid.New().Value : stream, version: 2,
        type: variant == "other type" ? OTHER_TYPE : TYPE);
      await _bodyAsync(conn, copy, variant == "other body" ? """{"amount": 8, "note": "x"}""" : """{"amount": 7, "note": "x"}""");
    }
    var store = _store();

    await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0, CancellationToken.None);
    var third = await store.ResolveRepeatedUnknownAsync(origin, [phantom], 3, "consumer-svc", _t0, CancellationToken.None);

    await Assert.That(third).IsEquivalentTo([new OriginPositionUnknownResolution(phantom, Excluded: false) { Escalated = true }])
      .Because("only the origin's own copy in the same stream proves the event a phantom; anything else is the operator's call, " +
               "and the answer that leaves it to them escalates it (#3015)");
    await Assert.That(await _flagsAsync(conn, phantom) & EXCLUDED_FLAG).IsEqualTo(0);
  }

  [Test]
  public async Task OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (answered, _) = await _phantomAsync(conn, origin);
    var (notAnswered, _) = await _phantomAsync(conn, origin);
    var (ofAnotherOrigin, _) = await _phantomAsync(conn, TrackedGuid.New().Value);
    var store = _store();

    await store.ResolveRepeatedUnknownAsync(origin, [answered, ofAnotherOrigin], 2, "consumer-svc", _t0, CancellationToken.None);
    var again = await store.ResolveRepeatedUnknownAsync(origin, [notAnswered], 2, "consumer-svc", _t0, CancellationToken.None);

    await Assert.That(again).IsEquivalentTo([new OriginPositionUnknownResolution(notAnswered, Excluded: false) { Escalated = true }]);
    var first = await store.ResolveRepeatedUnknownAsync(origin, [answered], 1, "consumer-svc", _t0, CancellationToken.None);
    await Assert.That(first).IsEquivalentTo([new OriginPositionUnknownResolution(answered, Excluded: false)])
      .Because("the other origin's event was not counted under this origin, and only the named events are resolved; this one " +
               "was escalated by the first answer that reached its bound, so a later answer does not escalate it again (#3015)");
  }

  [Test]
  public async Task AnAnswerAfterTheBound_ExcludesThePhantomAndRecordsNoUnknownAgain_AndAPhantomWithNoCopyIsReportedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (phantom, stream) = await _phantomAsync(conn, origin);
    var copy = await _seedAsync(conn, origin, 4_200, minutesAgo: 10, stream: stream, version: 2);
    await _bodyAsync(conn, copy, """{"amount": 7, "note": "x"}""");
    var (lonely, _) = await _phantomAsync(conn, origin);
    await using var services = _services(new StreamIntegrityOptions(), null, null, null);
    var logger = new AnswerLogger();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(), logger);
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, OriginServiceName = "origin-svc", Unknown = [phantom, lonely] };

    await receptor.HandleAsync(answer);
    await receptor.HandleAsync(answer);

    await Assert.That(await _flagsAsync(conn, phantom) & EXCLUDED_FLAG).IsEqualTo(EXCLUDED_FLAG)
      .Because("the third unknown answer, counting the one the seed recorded, resolves it");
    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_origin_position_unknown WHERE event_id = '{phantom}'"))
      .IsEqualTo(0L).Because("an excluded event's unknown answer is kept on its mark, never recorded again by the fill");
    await Assert.That(await _flagsAsync(conn, lonely) & EXCLUDED_FLAG).IsEqualTo(0);
    var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning).Message;
    await Assert.That(warning).Contains("1").And.Contains("origin-svc").And.Contains("UnknownAnswers");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("#2818"))).IsTrue();
  }

  [Test]
  public async Task AnAnswerOnAHostWithNoOptionsOrName_ResolvesByTheDefaultBound_AndOneWithItsName_PassesItAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (phantom, stream) = await _phantomAsync(conn, origin);
    var copy = await _seedAsync(conn, origin, 4_200, minutesAgo: 10, stream: stream, version: 2);
    await _bodyAsync(conn, copy, """{"amount": 7, "note": "x"}""");
    await using var databaseOnly = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();
    var bare = new OriginPositionsAnswerReceptor(databaseOnly.GetRequiredService<IServiceScopeFactory>(), new AnswerLogger());
    await using var named = _services(new StreamIntegrityOptions(), new IntegrityWireTransport(), null, null);
    var withName = new OriginPositionsAnswerReceptor(named.GetRequiredService<IServiceScopeFactory>(), new AnswerLogger());
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [phantom] };

    await bare.HandleAsync(answer);
    await withName.HandleAsync(answer);

    await Assert.That(await _flagsAsync(conn, phantom) & EXCLUDED_FLAG).IsEqualTo(EXCLUDED_FLAG)
      .Because("with no options registered the default bound of three applies, and a named host excludes as well");
  }
}
