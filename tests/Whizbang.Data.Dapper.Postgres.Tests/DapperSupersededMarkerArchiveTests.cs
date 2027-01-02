// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2435: a stream that holds a copy which gave up its body is archived to objects and restored like any other. Each line
/// of an object carries its event's locator, flag and key, so a restore brings the copy back as it left: still without a
/// body, still read as the newest whole copy of its key, every digest as it was before the archive. An object sent ahead
/// of the archive holds the same lines.
/// </summary>
/// <docs>fundamentals/events/body-locator#archive-and-restore</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresObjectArchiveStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresObjectArchiveStore.UploadAhead.cs</code-under-test>
public class DapperSupersededMarkerArchiveTests : PostgresTestBase {
  private static readonly string _type = TypeNameFormatter.Format(typeof(DapperSupersedingProbeKept));
  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private const string ROWS = """
    SELECT concat_ws('|', es.event_id, es.version, es.flags, es.commit_sequence, COALESCE(es.supersede_key, '<none>'),
                     COALESCE(es.supersede_group, '<none>'), COALESCE(es.supersede_slot_type, '<none>'),
                     COALESCE(es.supersede_slot_at::text, '<none>'), COALESCE(eb.locator_kind::text, '<inline>'),
                     COALESCE(eb.locator_target::text, '<none>'), COALESCE(eb.event_data::text, '<no content>'),
                     (eb.metadata IS NOT NULL)::text)
    FROM wh_event_store es LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = @stream ORDER BY es.version
    """;

  private const string DIGESTS = """
    SELECT concat_ws('|', origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    FROM wh_stream_digests WHERE stream_id = @stream ORDER BY 1
    """;

  [Test]
  public async Task ArchiveToObjects_ThenRestore_BringsTheMarkerBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync() {
    var events = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _markedStreamAsync(events, stream);
    var rows = await _linesAsync(ROWS, stream);
    var digests = await _linesAsync(DIGESTS, stream);
    await Assert.That(digests).IsNotEmpty().Because("precondition: the stream has folded digests, or their return proves nothing");
    // Two events an object: the marker and the copy it is read as are in different objects.
    var archive = new PostgresObjectArchiveStore(_database(), _objects());

    var written = await archive.WriteAsync(ArchiveBatch.WholeStream(stream));
    var archived = new List<ArchivedEvent>();
    await foreach (var e in archive.ReadAsync(stream, 0)) {
      archived.Add(e);
    }
    var restored = await archive.RestoreAsync(stream);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(archived.Select(e => e.EventId)).IsEquivalentTo([older, other, newer], CollectionOrdering.Matching);
    await Assert.That(archived[0].EventDataJson).IsNull().Because("the archived marker has no content of its own");
    await Assert.That(archived[0].Flags!.Value & (int)EventFlags.BodyNotInline).IsEqualTo((int)EventFlags.BodyNotInline)
      .Because("the archive carries the flag");
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _linesAsync(ROWS, stream)).IsEquivalentTo(rows, CollectionOrdering.Matching)
      .Because("every copy returns as it left: the marker with its locator and no content, each copy with its key");
    await Assert.That(await _linesAsync(DIGESTS, stream)).IsEquivalentTo(digests, CollectionOrdering.Matching)
      .Because("the digests are what they were before the archive");
    var read = await _listAsync(events.ReadAsync<DapperSupersedingProbeKept>(stream, 0));
    await Assert.That(read.Select(e => e.MessageId.Value)).IsEquivalentTo([older, other, newer], CollectionOrdering.Matching);
    await Assert.That(read[0].Payload.Revision).IsEqualTo(2).Because("the restored marker reads as the newest whole copy of its key");
    await Assert.That(read[0].BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer, _type));
    await Assert.That(read[2].BodyMarker).IsNull();
  }

  [Test]
  public async Task AnObjectSentAhead_HoldsTheLinesTheArchiveStages_SoTheWriteSendsNothingAgain_AndTheRestoreBringsTheMarkerBackAsync() {
    var objects = _objects();
    var archive = new PostgresObjectArchiveStore(_database(), objects);
    // The first write prepares and claims the location, so the next stream can be sent ahead.
    var events = _eventStore();
    // It is a copy of a grouped type that inherited its key's place from a removed older copy, as the reaper leaves one.
    var first = (Guid)TrackedGuid.New();
    await events.AppendAsync(first, new DapperSupersedingProbeCreated { StreamId = first, Model = "z" });
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
      _ = await conn.ExecuteAsync(
        "UPDATE wh_event_store SET supersede_slot_at = commit_sequence, supersede_slot_type = event_type WHERE stream_id = @first", new { first });
    }
    var inherited = await _linesAsync(ROWS, first);
    _ = await archive.WriteAsync(ArchiveBatch.WholeStream(first));
    _ = await archive.RestoreAsync(first);
    await Assert.That(inherited.Single()).Contains("|dapper-group-probe|").And.DoesNotContain("|<none>|<none>|<inline>")
      .Because("precondition: the copy holds a group and an inherited place");
    await Assert.That(await _linesAsync(ROWS, first)).IsEquivalentTo(inherited, CollectionOrdering.Matching)
      .Because("a copy returns with its group and the place it inherited");
    var stream = (Guid)TrackedGuid.New();
    _ = await _markedStreamAsync(events, stream);
    var rows = await _linesAsync(ROWS, stream);

    var upload = await archive.ReadForUploadAsync(stream);
    await Assert.That(upload).IsNotNull().Because("precondition: the stream is read for sending ahead");
    await upload!.SendAsync(CancellationToken.None);
    var sentAhead = _putsOf(objects, stream);
    var written = await archive.WriteAsync(upload);
    var restored = await archive.RestoreAsync(stream);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(sentAhead).IsEqualTo(2).Because("precondition: three events, two an object");
    await Assert.That(_putsOf(objects, stream)).IsEqualTo(sentAhead)
      .Because("the lines read ahead are the lines the archive stages, locator and key included, so no object is sent again");
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _linesAsync(ROWS, stream)).IsEquivalentTo(rows, CollectionOrdering.Matching);
  }

  // ── helpers ─────────────────────────────────────────────────────────────────────────────────

  // A key written, another key, then the first key replaced, and the older copy converted by the reaper under EnvelopeOnly.
  private async Task<(Guid Older, Guid Other, Guid Newer)> _markedStreamAsync(DapperPostgresEventStore store, Guid stream) {
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "a", Revision = 1 });
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "b", Revision = 10 });
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "a", Revision = 2 });
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _ = await conn.ExecuteAsync(
      "INSERT INTO wh_supersede_layouts (event_type, layout) VALUES (@type, 3) ON CONFLICT (event_type) DO UPDATE SET layout = 3",
      new { type = _type });
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    var converted = await conn.ExecuteScalarAsync<long>("SELECT rows_affected FROM wh_reap_superseded_events(5000)");
    await Assert.That(converted).IsEqualTo(1L).Because("precondition: the older copy is converted");
    var ids = (await conn.QueryAsync<Guid>("SELECT event_id FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    return (ids[0], ids[1], ids[2]);
  }

  private async Task<List<string>> _linesAsync(string sql, Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return [.. await conn.QueryAsync<string>(sql, new { stream })];
  }

  private static int _putsOf(InMemoryArchiveObjectStore objects, Guid stream) =>
    objects.Requests.Count(r => r.StartsWith("put ", StringComparison.Ordinal) && r.Contains(stream.ToString("D"), StringComparison.Ordinal));

  private static async Task<List<T>> _listAsync<T>(IAsyncEnumerable<T> read) {
    var list = new List<T>();
    await foreach (var item in read) {
      list.Add(item);
    }
    return list;
  }

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private static InMemoryArchiveObjectStore _objects() =>
    new(new FakeTimeProvider(_start), new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 });

  private DapperPostgresEventStore _eventStore() {
    var jsonOptions = Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }
}
