// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2962: the shape real origins hold. The origin's copy of a composite child records, as its first hop's cause, the inbound
/// command whose handling emitted the composite; the composite itself is stored only at the receiver, which derived its
/// children's ids before #2266 by hashing its own build's rendering of the type, an older contract version than either side
/// renders now. The asker sends every event it holds from the origin under the composite's prefix; the origin places them
/// only when its own copies of those types correspond exactly, by count and by type in ordinal order, and then by rank
/// (<c>wh_legacy_child_copies</c>, <c>wh_legacy_held_children</c>, migration 1160). Anything less leaves the prefix unknown.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
public partial class LegacyCompositeChildPositionSqlTests {
  private const string INT = "System.Int32, System.Private.CoreLib";

  // The rendering a receiver's build hashed before #2266: a contract version neither side renders now.
  private static string _olderContract => _versioned.Replace(
    _versioned[_versioned.IndexOf("Version=", StringComparison.Ordinal)..].Split(',')[0], "Version=1.65.0.0", StringComparison.Ordinal);

  /// <summary>
  /// The composite was [A, null, B, C], one type. The origin numbered its copies over the non-null children (0, 1, 2), the
  /// receiver by place in the composite (0, 2, 3). By rank, B is placed at B and C at C.
  /// </summary>
  [Test]
  public async Task PositionsOf_TheNullGapShape_PlacesEveryHeldChildAtItsOwnCopy_ByRankAsync() {
    await using var conn = await _openAsync();
    var (composite, copies) = await _originWroteAsync(conn, STORED, STORED, STORED);
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 2, _olderContract), _legacy(composite, 3, _olderContract)];

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync(held, new Catalog(typeof(string)), [_versioned],
      [.. held.Select(h => new HeldEvent(h, STORED))], archive: null, CancellationToken.None);

    for (var k = 0; k < 3; k++) {
      await Assert.That(answer.Single(l => l.EventId == held[k]).CommitSequence).IsEqualTo(await _sequenceAsync(conn, copies[k]))
        .Because($"the receiver's child {k} is the origin's copy {k}");
    }
  }

  /// <summary>
  /// #2991: a child placed by exact correspondence is answered with its copy's own id, so the asker can fold it under the
  /// id the origin folds at that position. An event the origin holds under the asked id itself is answered without one.
  /// </summary>
  [Test]
  public async Task PositionsOf_AChildPlacedByCorrespondence_IsAnsweredWithItsCopysOwnId_AndADirectAnswerWithNoneAsync() {
    await using var conn = await _openAsync();
    var (composite, copies) = await _originWroteAsync(conn, STORED, STORED, STORED);
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 2, _olderContract), _legacy(composite, 3, _olderContract)];

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync([.. held, copies[0]], new Catalog(typeof(string)),
      [_versioned], [.. held.Select(h => new HeldEvent(h, STORED))], archive: null, CancellationToken.None);

    for (var k = 0; k < 3; k++) {
      await Assert.That(answer.Single(l => l.EventId == held[k]).OriginEventId).IsEqualTo(copies[k])
        .Because($"the receiver's child {k} is the origin's copy {k}, which the origin folds under its own id");
    }
    await Assert.That(answer.Single(l => l.EventId == copies[0]).OriginEventId).IsNull()
      .Because("an event asked for by the origin's own id needs no other id");
  }

  [Test]
  public async Task PositionsOf_AReceiverMissingAChild_LeavesThePrefixUnknownAsync() {
    await using var conn = await _openAsync();
    var (composite, _) = await _originWroteAsync(conn, STORED, STORED, STORED);
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 3, _olderContract)];

    var answer = await _positionsAsync(held, [.. held.Select(h => new HeldEvent(h, STORED))]);

    await Assert.That(answer.All(l => l.State == "unknown")).IsTrue()
      .Because("two held against three copies: which copy is which cannot be told, so none is placed");
  }

  [Test]
  public async Task PositionsOf_ATypeMismatchAtOneRank_LeavesThePrefixUnknownAsync() {
    await using var conn = await _openAsync();
    var (composite, _) = await _originWroteAsync(conn, STORED, INT, STORED);
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 1, _olderContract), _legacy(composite, 2, _olderContract)];

    var answer = await _positionsAsync(held, [new(held[0], STORED), new(held[1], STORED), new(held[2], INT)]);

    await Assert.That(answer.All(l => l.State == "unknown")).IsTrue().Because("the second and third ranks disagree on type");
  }

  [Test]
  public async Task PositionsOf_AnEventTheOriginWroteUnderThePrefixOfAHeldTypeThatTheAskerLacks_LeavesThePrefixUnknownAsync() {
    await using var conn = await _openAsync();
    var (composite, _) = await _originWroteAsync(conn, STORED, STORED);
    // An event emitted while handling one of the children keeps the composite's first 80 bits.
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 0, "Emitted.WhileHandlingAChild, App"), TrackedGuid.New().Value,
      TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 1, _olderContract)];

    var answer = await _positionsAsync(held, [.. held.Select(h => new HeldEvent(h, STORED))]);

    await Assert.That(answer.All(l => l.State == "unknown")).IsTrue().Because("three origin events of the held type against two held");
  }

  /// <summary>
  /// Rolling deploy and the 984 pass: an asker that sends no held set gets today's answer (the hash pass, which places the
  /// shape it was written for and not the real one). With a held set the correspondence decides alone: the hash pass has the
  /// same blind spot as a lone match and is not run, so a set that does not correspond places nothing, even where the hash
  /// would have.
  /// </summary>
  [Test]
  public async Task PositionsOf_WithoutAHeldSetTheAnswerIsAsBefore_AndWithOneTheCorrespondenceAloneDecidesAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), composite, stream, 1);
    var (realComposite, _) = await _originWroteAsync(conn, STORED);
    var hashable = _legacy(composite, 0);
    var real = _legacy(realComposite, 0, _olderContract);
    var store = new OriginPositionStore(_connection());

    var olderAsker = await store.PositionsOfAsync([hashable, real], new Catalog(typeof(string)), [_versioned], CancellationToken.None);
    var inexact = await store.PositionsOfAsync([hashable], new Catalog(typeof(string)), [_versioned],
      [new HeldEvent(hashable, STORED), new HeldEvent(_legacy(composite, 5, _olderContract), STORED)], archive: null, CancellationToken.None);

    await Assert.That(olderAsker.Single(l => l.EventId == hashable).CommitSequence).IsEqualTo(await _sequenceAsync(conn, copy))
      .Because("the 984 shape (first hop names the composite, today's rendering) is placed by the hash, as before");
    await Assert.That(olderAsker.Single(l => l.EventId == real).State).IsEqualTo("unknown").Because("the real shape never was");
    await Assert.That(inexact.Single().State).IsEqualTo("unknown")
      .Because("two held against one copy do not correspond, and the hash's lone match is not taken on its own");
  }

  [Test]
  public async Task PositionsOf_AnArchivedAndAnUnstampedCopy_AreAnsweredWithTheirStatesAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _archiveAsync(conn, _originCopy(composite, 0), command, stream, sequence: 4242);
    _ = await _writeAsync(conn, _originCopy(composite, 1), command, stream, 1, stamped: false, scoped: false);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 1, _olderContract)];

    var answer = await _positionsAsync(held, [.. held.Select(h => new HeldEvent(h, STORED))]);

    await Assert.That(answer.Single(l => l.EventId == held[0])).IsEqualTo(new OriginPositionLookup(held[0], "archived", 4242, "tenant-a", STORED, stream) {
      OriginEventId = _originCopy(composite, 0),
    });
    await Assert.That(answer.Single(l => l.EventId == held[1])).IsEqualTo(new OriginPositionLookup(held[1], "unstamped", null, null, STORED, stream) {
      OriginEventId = _originCopy(composite, 1),
    })
      .Because("the origin holds the child but has not stamped it yet: the asker asks again next lap");
  }

  [Test]
  public async Task Copies_AreTheEventsWrittenHereUnderEachPrefix_BeforeTheBoundary_EachReadBoundedAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var crowded = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var first = await _writeAsync(conn, _originCopy(composite, 0), command, stream, 1);
    var second = await _writeAsync(conn, _originCopy(composite, 1), command, stream, 2);
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 2, "received"), command, stream, 3, origin: _received);
    var archived = CompositeChildIdentity.ForChild(composite, 3, "archived");
    await _archiveAsync(conn, archived, command, stream, sequence: 77);
    for (var i = 0; i < OriginPositionStore.MAX_COPIES_PER_PREFIX; i++) {
      _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(crowded, i, STORED), command, stream, 10 + i);
    }
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var late = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 4, "late"), command, stream, 400,
      createdAt: "NOW() + INTERVAL '1 hour'");
    var askedAfterTheBoundary = _legacy(Guid.Parse("fffffffe-0000-7000-8000-000000000001"), 0);

    var rows = await _copiesAsync(conn, _legacy(composite, 0, _olderContract), _legacy(composite, 7, _olderContract),
      askedAfterTheBoundary, _legacy(crowded, 0, _olderContract));

    var under = rows.Where(r => r.EventId == first || r.EventId == second || r.EventId == archived).ToList();
    await Assert.That(rows.Count(r => r.EventId == first)).IsEqualTo(1).Because("one read per prefix, however many asked ids share it");
    await Assert.That(under.Select(r => r.EventId)).IsEquivalentTo([first, second, archived])
      .Because("only what this service wrote under the prefix before the boundary, from the store and the archive table");
    await Assert.That(rows.Single(r => r.EventId == first))
      .IsEqualTo((rows.Single(r => r.EventId == first).PrefixOf, first, STORED, "positioned", (long?)await _sequenceAsync(conn, first), false));
    await Assert.That(rows.Single(r => r.EventId == archived).State).IsEqualTo("archived");
    await Assert.That(rows.Any(r => r.EventId == late)).IsFalse();
    var crowdedRows = rows.Where(r => !under.Contains(r)).ToList();
    await Assert.That(crowdedRows.Count).IsEqualTo(OriginPositionStore.MAX_COPIES_PER_PREFIX).Because("each read stops at its bound");
    await Assert.That(crowdedRows.All(r => r.Truncated)).IsTrue()
      .Because("a read that reached its bound says so, so the origin does not take what it read for the whole prefix");
  }

  /// <summary>
  /// #2962: the answer runs on the origin under load. Each prefix is one bounded range of the primary key of the store and of
  /// the archive table, never a scan of either, and visits at most <see cref="OriginPositionStore.MAX_COPIES_PER_PREFIX"/>
  /// rows of each, however many events lie under it.
  /// </summary>
  [Test]
  public async Task Copies_VisitAtMostTheBoundPerPrefix_ByPrimaryKeyRange_NeverAScanAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at)
      SELECT gen_random_uuid(), s, s, 'Order', 'Contracts.Other, Contracts', NULL, 1, nextval('wh_commit_seq'), NOW() - INTERVAL '1 hour'
      FROM (SELECT gen_random_uuid() AS s FROM generate_series(1, 5000)) g;
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), gen_random_uuid(), 'Contracts.Other, Contracts', '{}'::jsonb, '{}'::jsonb, NULL, 1,
             NOW() - INTERVAL '1 hour', g FROM generate_series(1, 5000) g;
      """);
    var command = TrackedGuid.New().Value;
    var wide = TrackedGuid.New().Value;
    var small = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    // A wide composite holding three times the bound, half of it received rather than written here, and a small one.
    for (var i = 0; i < 3 * OriginPositionStore.MAX_COPIES_PER_PREFIX; i++) {
      _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(wide, i, STORED), command, stream, i + 1,
        origin: i % 2 == 0 ? _received : null);
    }
    for (var i = 0; i < 3; i++) {
      _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(small, i, STORED), command, stream, 1000 + i);
    }
    await _execAsync(conn, "ANALYZE wh_event_store; ANALYZE wh_event_archive;");
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    Guid[] asked = [_legacy(wide, 3, _olderContract), _legacy(wide, 9, _olderContract), _legacy(small, 1, _olderContract)];

    var nodes = await _plansAsync(conn, async () => _ = await _copiesAsync(conn, asked));

    var reads = nodes.Where(n => n.Relation is "wh_event_store" or "wh_event_archive").ToList();
    await Assert.That(reads.Count(n => n.Relation == "wh_event_store")).IsGreaterThan(0).Because("precondition: the store is read");
    await Assert.That(reads.Count(n => n.Relation == "wh_event_archive")).IsGreaterThan(0).Because("precondition: the archive is read");
    var scans = reads.Where(n => n.Type != "Index Scan" && n.Type != "Index Only Scan").Select(n => $"{n.Type} on {n.Relation}").ToList();
    await Assert.That(scans).IsEmpty()
      .Because("each prefix is an ordered range of the primary key that stops at the bound; a scan, or a bitmap read sorted after, reads it all");
    foreach (var relation in new[] { "wh_event_store", "wh_event_archive" }) {
      var visited = reads.Where(n => n.Relation == relation).Sum(n => n.RowsReturned + n.RowsRemoved);
      await Assert.That(visited).IsLessThanOrEqualTo(2 * OriginPositionStore.MAX_COPIES_PER_PREFIX)
        .Because($"{relation}: two prefixes, at most the bound each, though {3 * OriginPositionStore.MAX_COPIES_PER_PREFIX} events lie under one");
    }
  }

  /// <summary>
  /// #2962, the asker's side: for each asked event the origin answered unknown, every event the asker holds from that origin
  /// under the event's composite prefix, from the store and the archive table; one bounded primary-key range per prefix, a
  /// range at its bound marked truncated.
  /// </summary>
  [Test]
  public async Task Held_AreTheEventsHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_EachReadBoundedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var crowded = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var asked = await _writeAsync(conn, _legacy(composite, 0, _olderContract), composite, stream, 1, origin: origin, stamped: false);
    var sibling = await _writeAsync(conn, _legacy(composite, 2, _olderContract), composite, stream, 2, origin: origin);
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 3, "from another origin"), composite, stream, 3, origin: other);
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 4, "written here"), composite, stream, 4);
    var archivedSibling = CompositeChildIdentity.ForChild(composite, 5, "archived");
    await _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence, origin_service_id)
      VALUES (@id, @stream, @type, '{}'::jsonb, '{}'::jsonb, NULL, 5, NOW() - INTERVAL '1 hour', 5, @origin)
      """, ("id", archivedSibling), ("stream", stream), ("type", INT), ("origin", origin));
    var notUnknown = await _writeAsync(conn, TrackedGuid.New().Value, composite, stream, 6, origin: origin, stamped: false);
    var crowdedAsked = Guid.Empty;
    for (var i = 0; i < OriginPositionStore.MAX_HELD_PER_PREFIX; i++) {
      var id = await _writeAsync(conn, _legacy(crowded, i, _olderContract), crowded, stream, 10 + i, origin: origin, stamped: false);
      crowdedAsked = i == 0 ? id : crowdedAsked;
    }
    await _execAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, answers) VALUES (@a, @o, 3), (@c, @o, 1)
      """, ("a", asked), ("c", crowdedAsked), ("o", origin));

    var held = await _heldAsync(conn, origin, asked, notUnknown, crowdedAsked);

    await Assert.That(held.Count).IsEqualTo(2).Because("one row per prefix of an asked event the origin answered unknown");
    var mine = held.Single(h => h.EventIds.Contains(asked));
    await Assert.That(mine.EventIds).IsEquivalentTo([asked, sibling, archivedSibling])
      .Because("everything held from that origin under the prefix, asked or not, positioned or not, archived or not; nothing from elsewhere");
    await Assert.That(mine.EventTypes[Array.IndexOf(mine.EventIds, archivedSibling)]).IsEqualTo(INT);
    await Assert.That(mine.Truncated).IsFalse();
    await Assert.That(held.Single(h => h != mine).Truncated).IsTrue().Because("a range at its bound says so, and is not sent");
  }

  /// <summary>
  /// #2991: an event this service excluded from integrity (an operator's exclusion, or a duplicate child excluded by rule,
  /// #2818) is not one the origin is asked to place; sent, it made the held count differ from the origin's copies and left the
  /// whole prefix unknown. It is left out of the held set from the store and the archive table alike, and still counts
  /// towards the read's bound, which the origin's read of its own copies counts the same way.
  /// </summary>
  [Test]
  public async Task Held_LeaveOutAnEventExcludedFromIntegrity_ButStillCountItTowardsTheBoundAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var crowded = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var asked = await _writeAsync(conn, _legacy(composite, 0, _olderContract), composite, stream, 1, origin: origin, stamped: false);
    var sibling = await _writeAsync(conn, _legacy(composite, 2, _olderContract), composite, stream, 2, origin: origin);
    var excluded = await _writeAsync(conn, _legacy(composite, 3, _olderContract), composite, stream, 3, origin: origin, stamped: false);
    await _execAsync(conn, "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 256 WHERE event_id = @id", ("id", excluded));
    var archivedExcluded = CompositeChildIdentity.ForChild(composite, 5, "archived");
    await _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence, origin_service_id, flags)
      VALUES (@id, @stream, @type, '{}'::jsonb, '{}'::jsonb, NULL, 5, NOW() - INTERVAL '1 hour', 5, @origin, 256)
      """, ("id", archivedExcluded), ("stream", stream), ("type", INT), ("origin", origin));
    var crowdedAsked = Guid.Empty;
    for (var i = 0; i < OriginPositionStore.MAX_HELD_PER_PREFIX; i++) {
      var id = await _writeAsync(conn, _legacy(crowded, i, _olderContract), crowded, stream, 10 + i, origin: origin, stamped: false);
      crowdedAsked = i == 0 ? id : crowdedAsked;
      if (i == 1) {
        await _execAsync(conn, "UPDATE wh_event_store SET flags = 256 WHERE event_id = @id", ("id", id));
      }
    }
    await _execAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, answers) VALUES (@a, @o, 3), (@c, @o, 1)
      """, ("a", asked), ("c", crowdedAsked), ("o", origin));

    var held = await _heldAsync(conn, origin, asked, crowdedAsked);

    var mine = held.Single(h => h.EventIds.Contains(asked));
    await Assert.That(mine.EventIds).IsEquivalentTo([asked, sibling])
      .Because("an event excluded from integrity is nothing the origin has to place, in the store or the archive");
    await Assert.That(mine.Truncated).IsFalse();
    await Assert.That(held.Single(h => h != mine).Truncated).IsTrue()
      .Because("the bound counts every event under the prefix, excluded or not, as the origin's read of its copies does");
  }

  [Test]
  public async Task TheRequestReceptor_PlacesTheNullGapShape_WithTheHeldSetTheAskerSentAsync() {
    await using var conn = await _openAsync();
    var (composite, copies) = await _originWroteAsync(conn, STORED, STORED, STORED);
    var transport = new IntegrityWireTransport();
    var json = JsonContextRegistry.CreateCombinedOptions();
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<ITransport>(transport)
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(json))
      .AddScoped<IWorkCoordinator>(_ => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), json))
      .BuildServiceProvider();
    Guid[] held = [_legacy(composite, 0, _olderContract), _legacy(composite, 2, _olderContract), _legacy(composite, 3, _olderContract)];

    await new RequestOriginPositionsReceptor(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RequestOriginPositionsReceptor>.Instance)
      .HandleAsync(new RequestOriginPositions {
        RequesterService = "consumer-svc",
        Topic = "consumer.inbox",
        EventIds = [held[1]],
        TypeRenderings = [_versioned],
        HeldUnderAskedPrefixes = [.. held.Select(h => new HeldEvent(h, STORED))],
      });

    var (envelope, _, _) = transport.Published.Single();
    var answer = (OriginPositionsAnswer)JsonSerializer.Deserialize(
      ((Whizbang.Core.Observability.MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(), json.GetTypeInfo(typeof(OriginPositionsAnswer)))!;
    await Assert.That(answer.Unknown).IsEmpty();
    await Assert.That(answer.Positions.Single().EventId).IsEqualTo(held[1]);
    await Assert.That(answer.Positions.Single().CommitSequence).IsEqualTo(await _sequenceAsync(conn, copies[1]));
    await Assert.That(answer.Positions.Single().OriginEventId).IsEqualTo(copies[1])
      .Because("#2991: the copy's own id travels with the position, through the framework's generated JSON context");
    await Assert.That(answer.SearchedHeldSet).IsTrue()
      .Because("#3087: the asker sent its held set, so an id this answer leaves unknown could not be placed by correspondence either");

    await new RequestOriginPositionsReceptor(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RequestOriginPositionsReceptor>.Instance)
      .HandleAsync(new RequestOriginPositions {
        RequesterService = "consumer-svc",
        Topic = "consumer.inbox",
        EventIds = [held[1]],
        TypeRenderings = [_versioned],
      });
    var (bare, _, _) = transport.Published[1];
    var withoutHeld = (OriginPositionsAnswer)JsonSerializer.Deserialize(
      ((Whizbang.Core.Observability.MessageEnvelope<JsonElement>)bare).Payload.GetRawText(), json.GetTypeInfo(typeof(OriginPositionsAnswer)))!;
    await Assert.That(withoutHeld.Unknown).IsEquivalentTo([held[1]]).Because("precondition: without the held set it cannot place the child");
    await Assert.That(withoutHeld.SearchedHeldSet).IsFalse()
      .Because("#3087: an ask without the held set says nothing about what correspondence could place");
  }

  /// <summary>
  /// #2991, both mixed-version directions of the optional field, on the real type through the framework's generated JSON
  /// context: an answer from an origin that predates it reads with no origin id, and an answer carrying it reads on a
  /// receiver that does not know it (an unknown member is ignored), with everything else as sent.
  /// </summary>
  [Test]
  public async Task OriginPosition_TheOriginsId_IsOptional_InBothMixedVersionDirectionsAsync() {
    var json = JsonContextRegistry.CreateCombinedOptions();
    var info = json.GetTypeInfo(typeof(OriginPositionsAnswer));
    var copy = TrackedGuid.New().Value;
    var asked = TrackedGuid.New().Value;
    var withId = new OriginPositionsAnswer {
      OriginServiceId = TrackedGuid.New().Value,
      Positions = [new OriginPosition(asked, 42) { OriginEventId = copy }],
      NotYetStamped = [],
      Unknown = [],
    };
    var withoutId = withId with { Positions = [new OriginPosition(asked, 42)] };

    var fromAnOlderOrigin = (OriginPositionsAnswer)JsonSerializer.Deserialize(JsonSerializer.Serialize(withoutId, info), info)!;
    var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(withId, info))!.AsObject();
    var position = node.Single(m => string.Equals(m.Key, nameof(OriginPositionsAnswer.Positions), StringComparison.OrdinalIgnoreCase))
      .Value!.AsArray()[0]!.AsObject();
    var originIdName = position.Single(m => string.Equals(m.Key, nameof(OriginPosition.OriginEventId), StringComparison.OrdinalIgnoreCase)).Key;
    var carried = position[originIdName]!.DeepClone();
    position.Remove(originIdName);
    position["aFieldThisReceiverDoesNotKnow"] = carried;
    var onAnOlderReceiver = (OriginPositionsAnswer)JsonSerializer.Deserialize(node.ToJsonString(), info)!;
    var roundTrip = (OriginPositionsAnswer)JsonSerializer.Deserialize(JsonSerializer.Serialize(withId, info), info)!;

    await Assert.That(fromAnOlderOrigin.Positions.Single().OriginEventId).IsNull();
    await Assert.That(fromAnOlderOrigin.Positions.Single().CommitSequence).IsEqualTo(42L);
    await Assert.That(onAnOlderReceiver.Positions.Single().CommitSequence).IsEqualTo(42L)
      .Because("a member the receiver does not know is ignored, not refused");
    await Assert.That(roundTrip.Positions.Single().OriginEventId).IsEqualTo(copy);
  }

  // ── fixture ───────────────────────────────────────────────────────────

  // The origin wrote a composite's children, one per type given, at its ordinals 0, 1, ..., each first hop naming the
  // inbound command; the composite itself is never stored here. Sets the legacy boundary after them.
  private static async Task<(Guid Composite, Guid[] Copies)> _originWroteAsync(NpgsqlConnection conn, params string[] types) {
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copies = new Guid[types.Length];
    for (var k = 0; k < types.Length; k++) {
      copies[k] = await _writeAsync(conn, _originCopy(composite, k), command, stream, k + 1, type: types[k]);
    }
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    return (composite, copies);
  }

  private Task<IReadOnlyList<OriginPositionLookup>> _positionsAsync(Guid[] asked, IReadOnlyList<HeldEvent> held) =>
    new OriginPositionStore(_connection()).PositionsOfAsync(asked, catalog: null, askerRenderings: null, held, archive: null,
      CancellationToken.None);

  private static Task _archiveAsync(NpgsqlConnection conn, Guid id, Guid cause, Guid stream, long sequence) =>
    _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence)
      VALUES (@id, @stream, @type, '{}'::jsonb, @meta::jsonb, jsonb_build_object('t', 'tenant-a'), 99, NOW() - INTERVAL '1 hour', @seq)
      """, ("id", id), ("stream", stream), ("type", STORED), ("meta", _metadata(cause)), ("seq", sequence));

  private static async Task<List<(Guid PrefixOf, Guid EventId, string Type, string State, long? Sequence, bool Truncated)>> _copiesAsync(
      NpgsqlConnection conn, params Guid[] asked) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT prefix_of, event_id, event_type, state, commit_sequence, truncated FROM wh_legacy_child_copies($1, $2)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = asked });
    cmd.Parameters.AddWithValue(OriginPositionStore.MAX_COPIES_PER_PREFIX);
    var rows = new List<(Guid, Guid, string, string, long?, bool)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetBoolean(5)));
    }
    return rows;
  }

  private static async Task<List<(Guid[] EventIds, string[] EventTypes, bool Truncated)>> _heldAsync(NpgsqlConnection conn, Guid origin,
      params Guid[] asked) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_ids, event_types, truncated FROM wh_legacy_held_children($1, $2, $3)";
    cmd.Parameters.AddWithValue(origin);
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = asked });
    cmd.Parameters.AddWithValue(OriginPositionStore.MAX_HELD_PER_PREFIX);
    var rows = new List<(Guid[], string[], bool)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetFieldValue<Guid[]>(0), reader.GetFieldValue<string[]>(1), reader.GetBoolean(2)));
    }
    return rows;
  }
}
