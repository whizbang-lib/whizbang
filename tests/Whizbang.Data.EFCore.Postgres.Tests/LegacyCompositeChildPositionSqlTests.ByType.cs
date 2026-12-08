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
/// command whose handling emitted the composite; the composite itself is stored only at the receiver, which derived the
/// child's id before #2266 by hashing its own build's rendering of the type, an older contract version than either side
/// renders now. The origin places the asked id at the one event it wrote before the boundary under the same composite prefix
/// and ordinal whose version-free type is the asker's (<c>wh_legacy_child_copies</c>, migration 1160), with no hash.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
public partial class LegacyCompositeChildPositionSqlTests {
  // The rendering a receiver's build hashed before #2266: a contract version neither side renders now.
  private static string _olderContract => _versioned.Replace(
    _versioned[_versioned.IndexOf("Version=", StringComparison.Ordinal)..].Split(',')[0], "Version=1.65.0.0", StringComparison.Ordinal);

  [Test]
  public async Task PositionsOf_TheRealShape_PlacesTheChildByItsPrefixOrdinalAndType_WithNoHashAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), command, stream, 1);
    _ = await _writeAsync(conn, _originCopy(composite, 1), command, stream, 2);
    await _execAsync(conn, "UPDATE wh_event_store SET supersede_key = 'k-1' WHERE event_id = @id", ("id", copy));
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var store = new OriginPositionStore(_connection());
    var asked = _legacy(composite, 0, _olderContract);

    var withTypes = await store.PositionsOfAsync([asked], new Catalog(typeof(string)), [_versioned],
      [new AskedEventsOfType(STORED, [asked])], archive: null, CancellationToken.None);
    var fromAnOlderAsker = await store.PositionsOfAsync([asked], new Catalog(typeof(string)), [_versioned], CancellationToken.None);
    var own = (await store.PositionsOfAsync([copy], CancellationToken.None)).Single();

    await Assert.That(_olderContract).IsNotEqualTo(_versioned).Because("precondition: the receiver hashed another contract version");
    await Assert.That(own.SlotPlace.HasValue).IsTrue().Because("precondition: the copy counts its key at a place");
    await Assert.That(withTypes.Single())
      .IsEqualTo(new OriginPositionLookup(asked, "positioned", await _sequenceAsync(conn, copy), "tenant-a", STORED, stream, own.SlotPlace))
      .Because("the copy is the one event written here under the asked id's composite prefix and ordinal with the asker's type");
    await Assert.That(fromAnOlderAsker.Single().State).IsEqualTo("unknown")
      .Because("an asker that sends no types is answered as before, and the hash path cannot place this shape");
  }

  [Test]
  public async Task PositionsOf_TwoEventsOfTheAskedTypeAtTheOrdinal_StayUnknownAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    _ = await _writeAsync(conn, _originCopy(composite, 2), command, stream, 1);
    // An event emitted while handling another of the composite's children keeps the composite's first 80 bits.
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 2, "emitted while handling a sibling"), command, stream, 2);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var asked = _legacy(composite, 2, _olderContract);

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync([asked], catalog: null, askerRenderings: null,
      [new AskedEventsOfType(STORED, [asked])], archive: null, CancellationToken.None);

    await Assert.That(answer.Single().State).IsEqualTo("unknown").Because("two candidates are an ambiguous answer, which is no answer");
  }

  [Test]
  public async Task PositionsOf_AnEventOfAnotherTypeAtTheOrdinal_StaysUnknownAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    _ = await _writeAsync(conn, _originCopy(composite, 0), command, stream, 1, type: "System.Int32, System.Private.CoreLib");
    _ = await _writeAsync(conn, _originCopy(composite, 1), command, stream, 2);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var atZero = _legacy(composite, 0, _olderContract);
    var atOne = _legacy(composite, 1, _olderContract);

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync([atZero, atOne], catalog: null, askerRenderings: null,
      [new AskedEventsOfType(STORED, [atZero]), new AskedEventsOfType("System.Int32, System.Private.CoreLib", [atOne])], archive: null,
      CancellationToken.None);

    await Assert.That(answer.Single(l => l.EventId == atZero).State).IsEqualTo("unknown")
      .Because("the only event at ordinal 0 is of another type than the asker stores the event under");
    await Assert.That(answer.Single(l => l.EventId == atOne).State).IsEqualTo("unknown")
      .Because("the asker stores the event at ordinal 1 under another type than the origin's event there");
  }

  [Test]
  public async Task PositionsOf_AnArchivedCopy_IsAnsweredWithItsArchivedPositionAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var archived = _originCopy(composite, 3);
    await _archiveAsync(conn, archived, command, stream, sequence: 4242);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var asked = _legacy(composite, 3, _olderContract);

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync([asked], catalog: null, askerRenderings: null,
      [new AskedEventsOfType(STORED, [asked])], archive: null, CancellationToken.None);

    await Assert.That(answer.Single()).IsEqualTo(new OriginPositionLookup(asked, "archived", 4242, "tenant-a", STORED, stream));
  }

  [Test]
  public async Task PositionsOf_AnUnstampedUnscopedCopy_IsAnsweredNotStampedYetAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    _ = await _writeAsync(conn, _originCopy(composite, 4), command, stream, 1, stamped: false, scoped: false);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var asked = _legacy(composite, 4, _olderContract);

    var answer = await new OriginPositionStore(_connection()).PositionsOfAsync([asked], catalog: null, askerRenderings: null,
      [new AskedEventsOfType(STORED, [asked])], archive: null, CancellationToken.None);

    await Assert.That(answer.Single()).IsEqualTo(new OriginPositionLookup(asked, "unstamped", null, null, STORED, stream))
      .Because("the origin holds the child but has not stamped it yet: the asker asks again next lap");
  }

  [Test]
  public async Task Copies_AreTheEventsWrittenHereAtTheAskedPrefixAndOrdinal_BeforeTheBoundary_EachReadBoundedAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var crowded = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), command, stream, 1);
    _ = await _writeAsync(conn, _originCopy(composite, 1), command, stream, 2);
    _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 0, "received"), command, stream, 3, origin: _received);
    var archived = CompositeChildIdentity.ForChild(composite, 0, "archived");
    await _archiveAsync(conn, archived, command, stream, sequence: 77);
    for (var i = 0; i < OriginPositionStore.MAX_COPIES_PER_ASKED_ID; i++) {
      _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(crowded, 5, $"crowded {i}"), command, stream, 10 + i);
    }
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var late = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 0, "late"), command, stream, 40,
      createdAt: "NOW() + INTERVAL '1 hour'");
    var asked = _legacy(composite, 0, _olderContract);
    var askedAfterTheBoundary = _legacy(Guid.Parse("fffffffe-0000-7000-8000-000000000001"), 0);
    var askedCrowded = _legacy(crowded, 5, _olderContract);

    var rows = await _copiesAsync(conn, asked, askedAfterTheBoundary, askedCrowded);

    await Assert.That(rows.Where(r => r.Asked == asked).Select(r => r.EventId)).IsEquivalentTo([copy, archived])
      .Because("only what this service wrote before the boundary at the asked id's prefix and ordinal, from the store and the archive table");
    await Assert.That(rows.Single(r => r.EventId == copy))
      .IsEqualTo((asked, copy, STORED, "positioned", (long?)await _sequenceAsync(conn, copy), false));
    await Assert.That(rows.Single(r => r.EventId == archived).State).IsEqualTo("archived");
    await Assert.That(rows.Any(r => r.EventId == late || r.Asked == askedAfterTheBoundary)).IsFalse();
    await Assert.That(rows.Count(r => r.Asked == askedCrowded)).IsEqualTo(OriginPositionStore.MAX_COPIES_PER_ASKED_ID)
      .Because("each read stops at its bound");
    await Assert.That(rows.Where(r => r.Asked == askedCrowded).All(r => r.Truncated)).IsTrue()
      .Because("a read that reached its bound says so, so the origin does not take one of them for the only candidate");
  }

  /// <summary>
  /// #2962: the answer runs on the origin under load. Each asked id is one bounded range of the primary key of the store and
  /// of the archive table (its composite prefix and ordinal), never a scan of either, and visits at most
  /// <see cref="OriginPositionStore.MAX_COPIES_PER_ASKED_ID"/> rows of each, however many events share the composite or the
  /// ordinal.
  /// </summary>
  [Test]
  public async Task Copies_VisitAtMostTheBoundPerAskedId_ByPrimaryKeyRange_NeverAScanAsync() {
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
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    // A wide composite: children at many ordinals, and more events at the asked ordinal than the bound (received ones too).
    for (var ordinal = 0; ordinal < 200; ordinal++) {
      _ = await _writeAsync(conn, _originCopy(composite, ordinal), command, stream, ordinal + 1);
    }
    for (var i = 0; i < 5 * OriginPositionStore.MAX_COPIES_PER_ASKED_ID; i++) {
      _ = await _writeAsync(conn, CompositeChildIdentity.ForChild(composite, 7, $"also at 7: {i}"), command, stream, 300 + i,
        origin: i % 2 == 0 ? _received : null);
    }
    await _execAsync(conn, "ANALYZE wh_event_store; ANALYZE wh_event_archive;");
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    Guid[] asked = [_legacy(composite, 3, _olderContract), _legacy(composite, 7, _olderContract), _legacy(composite, 150, _olderContract)];

    var nodes = await _plansAsync(conn, async () => _ = await _copiesAsync(conn, asked));

    var reads = nodes.Where(n => n.Relation is "wh_event_store" or "wh_event_archive").ToList();
    await Assert.That(reads.Count(n => n.Relation == "wh_event_store")).IsGreaterThan(0).Because("precondition: the store is read");
    await Assert.That(reads.Count(n => n.Relation == "wh_event_archive")).IsGreaterThan(0).Because("precondition: the archive is read");
    await Assert.That(reads.Any(n => n.Type is "Seq Scan" or "Bitmap Heap Scan")).IsFalse()
      .Because("each asked id is a range of the primary key; a scan reads the whole table per answer");
    foreach (var relation in new[] { "wh_event_store", "wh_event_archive" }) {
      var visited = reads.Where(n => n.Relation == relation).Sum(n => n.RowsReturned + n.RowsRemoved);
      await Assert.That(visited).IsLessThanOrEqualTo(asked.Length * OriginPositionStore.MAX_COPIES_PER_ASKED_ID)
        .Because($"{relation}: at most the bound per asked id, though 280 events share the composite and 81 the ordinal 7");
    }
  }

  [Test]
  public async Task TheRequestReceptor_PlacesTheRealShape_WithTheTypesTheAskerSentAsync() {
    await using var conn = await _openAsync();
    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), command, TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var transport = new IntegrityWireTransport();
    var json = JsonContextRegistry.CreateCombinedOptions();
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<ITransport>(transport)
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(json))
      .AddScoped<IWorkCoordinator>(_ => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), json))
      .BuildServiceProvider();
    var asked = _legacy(composite, 0, _olderContract);

    await new RequestOriginPositionsReceptor(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RequestOriginPositionsReceptor>.Instance)
      .HandleAsync(new RequestOriginPositions {
        RequesterService = "consumer-svc",
        Topic = "consumer.inbox",
        EventIds = [asked],
        TypeRenderings = [_versioned],
        AskedTypes = [new AskedEventsOfType(STORED, [asked])],
      });

    var (envelope, _, _) = transport.Published.Single();
    var answer = (OriginPositionsAnswer)JsonSerializer.Deserialize(
      ((Whizbang.Core.Observability.MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(), json.GetTypeInfo(typeof(OriginPositionsAnswer)))!;
    await Assert.That(answer.Unknown).IsEmpty();
    await Assert.That(answer.Positions.Single().EventId).IsEqualTo(asked);
    await Assert.That(answer.Positions.Single().CommitSequence).IsEqualTo(await _sequenceAsync(conn, copy));
  }

  // ── fixture ───────────────────────────────────────────────────────────

  private static Task _archiveAsync(NpgsqlConnection conn, Guid id, Guid cause, Guid stream, long sequence) =>
    _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence)
      VALUES (@id, @stream, @type, '{}'::jsonb, @meta::jsonb, jsonb_build_object('t', 'tenant-a'), 99, NOW() - INTERVAL '1 hour', @seq)
      """, ("id", id), ("stream", stream), ("type", STORED), ("meta", _metadata(cause)), ("seq", sequence));

  private static async Task<List<(Guid Asked, Guid EventId, string Type, string State, long? Sequence, bool Truncated)>> _copiesAsync(
      NpgsqlConnection conn, params Guid[] asked) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT asked_id, event_id, event_type, state, commit_sequence, truncated FROM wh_legacy_child_copies($1, $2)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = asked });
    cmd.Parameters.AddWithValue(OriginPositionStore.MAX_COPIES_PER_ASKED_ID);
    var rows = new List<(Guid, Guid, string, string, long?, bool)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetBoolean(5)));
    }
    return rows;
  }
}
