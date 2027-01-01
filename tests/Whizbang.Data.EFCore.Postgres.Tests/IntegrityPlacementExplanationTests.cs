// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3035: a whole-history comparison names a bucket whose stored digest differs from the origin's only by composite
/// children placed by correspondence as known, explained by the placements, and nothing else: the stored digest with each
/// recorded child read under the origin's id must equal the origin's digest, lanes and count.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityPlacementExplanation.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PlacedChildCorrectionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
[Category("Integration")]
[Category("Shard4")]
public class IntegrityPlacementExplanationTests : EFCoreTestBase {
  private const string TYPE = PlacedChildSql.TYPE;
  private static readonly Guid _stream = Guid.Parse("01a26250-0000-7000-8000-000000000001");
  private static readonly DateTimeOffset _t0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

  // ── the arithmetic ─────────────────────────────────────────────────

  [Test]
  public async Task Explains_OnlyADigestEqualToTheOriginsOnceCorrected_WithTheSameCountAsync() {
    var origin = _digest(_stream, 0b1010, 0b0110, 3);
    var correction = _digest(_stream, 0b0011, 0b0101, 0);
    var explanation = new IntegrityPlacementExplanation(new Dictionary<IntegrityBucket, StreamDigest> {
      [new IntegrityBucket(null, TYPE, _stream)] = correction,
    });

    await Assert.That(explanation.Explains(origin, null)).IsFalse().Because("a bucket this service holds nothing of is no placement");
    await Assert.That(explanation.Explains(origin, _digest(_stream, 0b1010 ^ 0b0011, 0b0110 ^ 0b0101, 2))).IsFalse()
      .Because("a count that differs is a missing or extra event, which no placement explains");
    await Assert.That(explanation.Explains(origin, _digest(_stream, 0b1010, 0b0110 ^ 0b0101, 3))).IsFalse()
      .Because("the first hash lane must agree once corrected");
    await Assert.That(explanation.Explains(origin, _digest(_stream, 0b1010 ^ 0b0011, 0b0110, 3))).IsFalse()
      .Because("and the second");
    await Assert.That(explanation.Known).IsEqualTo(0);
    await Assert.That(explanation.Explains(origin, _digest(_stream, 0b1010 ^ 0b0011, 0b0110 ^ 0b0101, 3))).IsTrue()
      .Because("both lanes agree once each child reads under the origin's id, and the count is the origin's");
    await Assert.That(explanation.Explains(_digest(Guid.Empty, 1, 1, 1), _digest(Guid.Empty, 0, 0, 1))).IsFalse()
      .Because("a bucket holding no placed child has no correction");
    await Assert.That(explanation.Known).IsEqualTo(1).Because("each bucket explained is counted once");
  }

  [Test]
  public async Task Record_CountsTheKnownBuckets_ByOriginAndLevel_AndNothingWhenThereAreNoneAsync() {
    var origin = _digest(_stream, 1, 2, 1);
    var explanation = new IntegrityPlacementExplanation(new Dictionary<IntegrityBucket, StreamDigest> {
      [new IntegrityBucket(null, TYPE, _stream)] = _digest(_stream, 1, 2, 0),
    });
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    // A passive counter is observed at collection (RecordObservableInstruments); its series read zero until counted.
    var measured = new List<(long Value, string? Level)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        // This test's own counter: other tests in the process create counters of the same name.
        if (ReferenceEquals(instrument, metrics.PlacementExplainedBuckets.Instrument)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? level = null;
      foreach (var tag in tags) {
        level = tag.Key == "level" ? tag.Value as string : level;
      }
      if (value > 0) {
        measured.Add((value, level));
      }
    });
    listener.Start();
    var withMetrics = new ServiceCollection().AddSingleton(metrics).BuildServiceProvider();
    var message = _manifest([origin], ManifestLevel.Streams, computedThrough: null);

    explanation.Record(withMetrics, NullLogger.Instance, message);
    listener.RecordObservableInstruments();
    await Assert.That(measured).IsEmpty().Because("nothing was explained yet, so nothing is counted");

    _ = explanation.Explains(origin, _digest(_stream, 0, 0, 1));
    explanation.Record(withMetrics, NullLogger.Instance, message);
    explanation.Record(new ServiceCollection().BuildServiceProvider(), NullLogger.Instance, message);
    listener.RecordObservableInstruments();

    await Assert.That(measured).IsEquivalentTo([(1L, (string?)"Streams")])
      .Because("the known bucket is counted where metrics are registered, and only logged where they are not");
  }

  // ── reading the corrections ────────────────────────────────────────

  [Test]
  public async Task ForAsync_AWholeHistoryAnswer_ReadsTheCorrectionsOfTheBucketsThatDiffer_ByStreamAndByTypeAsync() {
    var s = await _placedAsync();
    var services = _services();

    var byStream = await IntegrityPlacementExplanation.ForAsync(services,
      _manifest([s.OriginStream], ManifestLevel.Streams, computedThrough: null), _local(s.StoredStream), CancellationToken.None);
    var byType = await IntegrityPlacementExplanation.ForAsync(services,
      _manifest([s.OriginType], ManifestLevel.Types, computedThrough: null), _local(s.StoredType), CancellationToken.None);

    await Assert.That(byStream.Explains(s.OriginStream, s.StoredStream)).IsTrue()
      .Because("the stream's stored digest differs from the origin's only by its placed children");
    await Assert.That(byType.Explains(s.OriginType, s.StoredType)).IsTrue()
      .Because("and so does the type's stored roll-up, by the same children");
    await Assert.That(byStream.Explains(s.OriginStream with { DigestLo = s.OriginStream.DigestLo ^ 1 }, s.StoredStream)).IsFalse()
      .Because("an origin digest that differs by anything more is not explained");
  }

  [Test]
  public async Task ForAsync_AWindowedAnswer_NothingThatDiffers_OrNoStore_ExplainsNothingAsync() {
    var s = await _placedAsync();

    var windowed = await IntegrityPlacementExplanation.ForAsync(_services(),
      _manifest([s.OriginStream], ManifestLevel.Streams, computedThrough: 100), _local(s.StoredStream), CancellationToken.None);
    var equal = await IntegrityPlacementExplanation.ForAsync(_services(),
      _manifest([s.StoredStream], ManifestLevel.Streams, computedThrough: null), _local(s.StoredStream), CancellationToken.None);
    var noStore = await IntegrityPlacementExplanation.ForAsync(new ServiceCollection().BuildServiceProvider(),
      _manifest([s.OriginStream], ManifestLevel.Streams, computedThrough: null), _local(s.StoredStream), CancellationToken.None);
    var heldNothing = await IntegrityPlacementExplanation.ForAsync(_services(),
      _manifest([s.OriginStream], ManifestLevel.Streams, computedThrough: null), _local(), CancellationToken.None);

    await Assert.That(windowed.Explains(s.OriginStream, s.StoredStream)).IsFalse()
      .Because("a windowed fold already reads each placed child under the origin's id: nothing is left to explain");
    await Assert.That(equal.Explains(s.OriginStream, s.StoredStream)).IsFalse()
      .Because("no bucket differed, so no correction was read");
    await Assert.That(noStore.Explains(s.OriginStream, s.StoredStream)).IsFalse().Because("without a store nothing is read");
    await Assert.That(heldNothing.Explains(s.OriginStream, null)).IsFalse()
      .Because("a bucket this service holds nothing of differs, and no placement explains it");
  }

  /// <summary>
  /// The store on its own: reached through the connection's search path (no schema), it reads every type when none is
  /// named and every stream when none is, and keeps each bucket's tenant, reading the empty tenant as none.
  /// </summary>
  [Test]
  public async Task StoredCorrections_WithoutASchemaOrANamedType_ReadsEveryTypesBuckets_UnderTheirTenantsAsync() {
    await using var conn = await PlacedChildSql.OpenAsync(ConnectionString);
    var origin = TrackedGuid.New().Value;
    const string OTHER = "Whizbang.Tests.OtherPlacedChildEvent, Whizbang.Tests";
    // Children whose events this store no longer holds (as after a cut): the record alone names their bucket.
    var (plain, tenanted, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    foreach (var (child, tenant, type) in new[] { (plain, "", TYPE), (tenanted, "tenant-a", TYPE), (other, "", OTHER) }) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_placed_child_origin_ids
          (event_id, origin_service_id, origin_event_id, origin_commit_sequence, recorded_at, scope_tenant, event_type, stream_id)
        VALUES (@e, @o, @oe, 7, NOW(), @t, @ty, @s)
        """;
      cmd.Parameters.AddWithValue("e", child);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.AddWithValue("oe", TrackedGuid.New().Value);
      cmd.Parameters.AddWithValue("t", tenant);
      cmd.Parameters.AddWithValue("ty", type);
      cmd.Parameters.AddWithValue("s", _stream);
      _ = await cmd.ExecuteNonQueryAsync();
    }
    var store = new PlacedChildCorrectionStore(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, null));

    var rows = await store.StoredCorrectionsAsync(origin, null, null, byStream: true, CancellationToken.None);
    var named = await store.StoredCorrectionsAsync(origin, [OTHER], null, byStream: true, CancellationToken.None);

    await Assert.That(rows.Select(r => (r.TenantScope, r.EventType, r.StreamId)))
      .IsEquivalentTo([((string?)null, TYPE, _stream), ("tenant-a", TYPE, _stream), (null, OTHER, _stream)])
      .Because("no named type reads every type's buckets, each under its own tenant, the empty tenant as none");
    await Assert.That(rows.All(r => r.EventCount == 0)).IsTrue().Because("a correction never changes the count");
    var expected = await _foldAsync(conn, _stream,
      "SELECT bit_xor(_wh_digest_lane(p.event_id, 0) # _wh_digest_lane(p.origin_event_id, 0)), "
      + "bit_xor(_wh_digest_lane(p.event_id, 1) # _wh_digest_lane(p.origin_event_id, 1)), 0 "
      + "FROM wh_placed_child_origin_ids p WHERE p.event_id = ANY(@ids)", null, [tenanted]);
    var tenantRow = rows.Single(r => r.TenantScope == "tenant-a");
    await Assert.That((tenantRow.DigestLo, tenantRow.DigestHi)).IsEqualTo((expected.DigestLo, expected.DigestHi))
      .Because("the correction reads the child under its origin's id in place of its own");
    await Assert.That(named.Select(r => r.EventType)).IsEquivalentTo([OTHER]).Because("a named type reads its buckets alone");
  }

  // ── plumbing ───────────────────────────────────────────────────────

  private sealed record Placed(StreamDigest StoredStream, StreamDigest OriginStream, StreamDigest StoredType, StreamDigest OriginType);

  /// <summary>One stream received with two children placed under the origin's ids, and its digests on both sides.</summary>
  private async Task<Placed> _placedAsync() {
    await using var conn = await PlacedChildSql.OpenAsync(ConnectionString);
    await PlacedChildSql.EpochWidthAsync(conn, 2);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    Guid own = TrackedGuid.New().Value;
    Guid[] legacy = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    Guid[] origins = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    await PlacedChildSql.ReceiveAsync(conn, origin, stream, [(own, 1), (legacy[0], null), (legacy[1], null)]);
    _ = await PlacedChildSql.Store(ConnectionString).FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [
        new OriginPosition(legacy[0], 2) { OriginEventId = origins[0] },
        new OriginPosition(legacy[1], 3) { OriginEventId = origins[1] },
      ],
    }, _t0, CancellationToken.None);
    _originId = origin;
    var stored = await _foldAsync(conn, stream, "SELECT digest_lo, digest_hi, event_count FROM wh_stream_digests WHERE origin_service_id = @o AND stream_id = @s", origin);
    var theirs = await _foldAsync(conn, stream, "SELECT bit_xor(_wh_digest_lane(i, 0)), bit_xor(_wh_digest_lane(i, 1)), count(*) FROM unnest(@ids) AS i",
      null, [own, .. origins]);
    return new Placed(stored, theirs, stored with { StreamId = Guid.Empty }, theirs with { StreamId = Guid.Empty });
  }

  private Guid _originId;

  private static async Task<StreamDigest> _foldAsync(NpgsqlConnection conn, Guid stream, string sql, Guid? origin, Guid[]? ids = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    if (origin is Guid o) {
      cmd.Parameters.AddWithValue("o", o);
      cmd.Parameters.AddWithValue("s", stream);
    }
    if (ids is not null) {
      cmd.Parameters.AddWithValue(nameof(ids), ids);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return _digest(stream, reader.GetInt64(0), reader.GetInt64(1), Convert.ToInt32(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture));
  }

  private ServiceProvider _services() => new ServiceCollection()
    .AddSingleton(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public"))
    .BuildServiceProvider();

  private IntegrityManifest _manifest(List<StreamDigest> digests, ManifestLevel level, long? computedThrough) => new() {
    ManifestStreamId = _originId,
    OriginServiceId = _originId,
    OriginServiceName = "origin-svc",
    Digests = digests,
    Level = level,
    ComputedThrough = computedThrough,
  };

  private static Dictionary<(string? TenantScope, string EventType, Guid StreamId), StreamDigest> _local(params StreamDigest[] digests) =>
    digests.ToDictionary(d => (d.TenantScope, d.EventType, d.StreamId));

  private static StreamDigest _digest(Guid stream, long lo, long hi, int count) => new() {
    TenantScope = null,
    EventType = TYPE,
    StreamId = stream,
    DigestLo = lo,
    DigestHi = hi,
    EventCount = count,
  };
}
