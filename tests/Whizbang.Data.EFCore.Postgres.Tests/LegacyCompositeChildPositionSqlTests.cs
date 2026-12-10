// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2868: an origin asked for the position of a composite child under the id a receiver derived before #2266 answers with
/// its own copy's position. The receiver hashed its versioned assembly-qualified name; the origin stored the child under
/// another id with the same composite prefix and ordinal. These run the real <c>wh_legacy_composite_child_candidates</c>
/// (migration 984) and the origin's answer (<see cref="OriginPositionStore.PositionsOfAsync(IReadOnlyList{Guid}, IMessageTypeCatalog?, CancellationToken)"/>).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/984_AnOriginPlacesAChildByItsLegacyId.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
[Category("Integration")]
[Category("Shard5")]
public partial class LegacyCompositeChildPositionSqlTests : EFCoreTestBase {
  private const string STORED = "System.String, System.Private.CoreLib";
  private static readonly Guid _received = Guid.Parse("0b000000-0000-0000-0000-0000000000b1");

  // The receiver's own build's rendering, version and all.
#pragma warning disable RS0030 // the versioned name is exactly what the pre-#2266 receiver hashed
  private static readonly string _versioned = typeof(string).AssemblyQualifiedName!;
#pragma warning restore RS0030

  // A receiver on another build of the contract assembly rendered another version.
  private static readonly string _anotherBuild = _versioned.Replace("Version=", "Version=9.", StringComparison.Ordinal);

  [Test]
  public async Task Candidates_AreTheEventsWrittenHereUnderTheAskedComposite_BeforeTheBoundaryAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var first = await _writeAsync(conn, _originCopy(composite, 0), composite, stream, 1);
    var second = await _writeAsync(conn, _originCopy(composite, 1), composite, stream, 2);
    var received = await _writeAsync(conn, _originCopy(composite, 2), composite, stream, 3, origin: _received);
    var archived = _originCopy(composite, 3);
    await _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence)
      VALUES (@id, @stream, @type, '{}'::jsonb, @meta::jsonb, jsonb_build_object('t', 'tenant-a'), 4, NOW() - INTERVAL '1 hour', 999)
      """, ("id", archived), ("stream", stream), ("type", STORED), ("meta", _metadata(composite)));
    _ = await _writeAsync(conn, _originCopy(other, 0), other, stream, 5);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var late = await _writeAsync(conn, _originCopy(composite, 4), composite, stream, 6, createdAt: "NOW() + INTERVAL '1 hour'");
    // An id whose embedded time is past the boundary was derived after #2266, so it is not looked up.
    var askedAfterTheBoundary = _legacy(Guid.Parse("fffffffe-0000-7000-8000-000000000001"), 0);

    var rows = await _candidatesAsync(conn, _legacy(composite, 0), _legacy(composite, 1), askedAfterTheBoundary);

    await Assert.That(rows.Select(r => r.EventId)).IsEquivalentTo([first, second, archived])
      .Because("only what this service wrote under the asked composite before the boundary is a candidate, read once per composite");
    await Assert.That(rows.Single(r => r.EventId == first))
      .IsEqualTo((first, (Guid?)composite, STORED, "positioned", (long?)await _sequenceAsync(conn, first)));
    await Assert.That(rows.Single(r => r.EventId == archived).State).IsEqualTo("archived");
    await Assert.That(rows.Any(r => r.EventId == received || r.EventId == late)).IsFalse();
  }

  [Test]
  public async Task Candidates_ReadARangeOfThePrimaryKey_NeverTheStoreAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at)
      SELECT gen_random_uuid(), s, s, 'Order', 'Contracts.Other, Contracts', NULL, 1, nextval('wh_commit_seq'), NOW() - INTERVAL '1 hour'
      FROM (SELECT gen_random_uuid() AS s FROM generate_series(1, 5000)) g;
      ANALYZE wh_event_store;
      """);
    var composite = TrackedGuid.New().Value;
    _ = await _writeAsync(conn, _originCopy(composite, 0), composite, TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");

    var nodes = await _plansAsync(conn, async () => _ = await _candidatesAsync(conn, _legacy(composite, 0)));

    var storeReads = nodes.Where(n => n.Relation == "wh_event_store").ToList();
    await Assert.That(storeReads).IsNotEmpty().Because("precondition: the lookup reads the store");
    await Assert.That(storeReads.Any(n => n.Type == "Seq Scan")).IsFalse()
      .Because("the candidates are a range of the primary key; a sequential scan reads the whole store per answer");
    await Assert.That(storeReads.Max(n => n.RowsReturned)).IsLessThanOrEqualTo(1);
  }

  [Test]
  public async Task PositionsOf_AnswersALegacyChildId_WithTheChildsPositionAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 1), composite, stream, 1);
    _ = await _writeAsync(conn, _originCopy(composite, 2), composite, stream, 2, stamped: false, scoped: false);
    _ = await _writeAsync(conn, _originCopy(composite, 3), composite, stream, 3, body: false);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var store = new OriginPositionStore(_connection());
    var asked = _legacy(composite, 1);
    var never = TrackedGuid.New().Value;

    var answer = await store.PositionsOfAsync([asked, copy, never, _legacy(composite, 2), _legacy(composite, 3)],
      new Catalog(typeof(string)), CancellationToken.None);
    var allKnown = await store.PositionsOfAsync([copy], new Catalog(typeof(string)), CancellationToken.None);
    var withoutCatalog = await store.PositionsOfAsync([asked], CancellationToken.None);

    var sequence = await _sequenceAsync(conn, copy);
    await Assert.That(answer.Single(l => l.EventId == asked))
      .IsEqualTo(new OriginPositionLookup(asked, "positioned", sequence, "tenant-a", STORED, stream) { OriginEventId = copy })
      .Because("the asked id is the child's pre-#2266 id, so it is answered with the origin's copy of that child");
    await Assert.That(answer.Single(l => l.EventId == copy).CommitSequence).IsEqualTo(sequence);
    await Assert.That(answer.Single(l => l.EventId == never).State).IsEqualTo("unknown");
    await Assert.That(answer.Single(l => l.EventId == _legacy(composite, 2)))
      .IsEqualTo(new OriginPositionLookup(_legacy(composite, 2), "unstamped", null, null, STORED, stream) {
        OriginEventId = _originCopy(composite, 2),
      })
      .Because("a copy not stamped yet is answered so, and asked again");
    await Assert.That(answer.Single(l => l.EventId == _legacy(composite, 3)).State).IsEqualTo("unknown")
      .Because("a copy with no stored first hop names no composite, so nothing can be recomputed from it");
    await Assert.That(allKnown.Single().State).IsEqualTo("positioned");
    await Assert.That(withoutCatalog.Single().State).IsEqualTo("unknown").Because("without the types nothing can be recomputed");
  }

  /// <summary>
  /// #2868 with #2865: an origin answers a superseding event with the place its own lane counts the event's key at, so an
  /// asker whose copy sits at another place takes this one and stops asking. An asker holding a composite child under its
  /// pre-#2266 id asks under that id; the origin places it through its own copy of the child, and that copy's key place is
  /// part of the answer. Without it the asker's place check never confirms, and it asks again every recheck interval.
  /// </summary>
  [Test]
  public async Task PositionsOf_ALegacyChildIdOfASupersedingEvent_CarriesItsKeysPlaceAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), composite, TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_event_store SET supersede_key = 'k-1' WHERE event_id = @id", ("id", copy));
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var store = new OriginPositionStore(_connection());
    var asked = _legacy(composite, 0);

    var own = (await store.PositionsOfAsync([copy], CancellationToken.None)).Single();
    var answer = (await store.PositionsOfAsync([asked], new Catalog(typeof(string)), CancellationToken.None)).Single();

    await Assert.That(own.SlotPlace.HasValue).IsTrue().Because("precondition: the origin's own copy counts its key at a place");
    await Assert.That(answer.State).IsEqualTo("positioned");
    await Assert.That(answer.SlotPlace).IsEqualTo(own.SlotPlace)
      .Because("the legacy id names the same event, so it is answered with the same key place");
  }

  /// <summary>
  /// #2868: a receiver on another build of the contract assembly hashed another version, which the origin cannot render;
  /// the asker sends its own rendering, and the origin recomputes with it, with or without a catalog of its own.
  /// </summary>
  [Test]
  public async Task PositionsOf_WithTheAskersRendering_PlacesAChildItDerivedUnderAnotherBuildAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), composite, TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var store = new OriginPositionStore(_connection());
    var asked = _legacy(composite, 0, _anotherBuild);

    var withIt = await store.PositionsOfAsync([asked], catalog: null, [_anotherBuild], CancellationToken.None);
    var withoutIt = await store.PositionsOfAsync([asked], new Catalog(typeof(string)), askerRenderings: null, CancellationToken.None);

    await Assert.That(withIt.Single().State).IsEqualTo("positioned");
    await Assert.That(withIt.Single().CommitSequence).IsEqualTo(await _sequenceAsync(conn, copy));
    await Assert.That(withoutIt.Single().State).IsEqualTo("unknown").Because("the origin's own build renders another version");
  }

  [Test]
  public async Task TheRequestReceptor_RecomputesWithTheAskersRenderings_AndAnswersTheLegacyIdAsync() {
    await using var conn = await _openAsync();
    var composite = TrackedGuid.New().Value;
    var copy = await _writeAsync(conn, _originCopy(composite, 0), composite, TrackedGuid.New().Value, 1);
    await _execAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var transport = new IntegrityWireTransport();
    var json = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<ITransport>(transport)
      .AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(json))
      .AddScoped<IWorkCoordinator>(_ => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), json))
      .BuildServiceProvider();
    var asked = _legacy(composite, 0, _anotherBuild);

    await new RequestOriginPositionsReceptor(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RequestOriginPositionsReceptor>.Instance)
      .HandleAsync(new RequestOriginPositions {
        RequesterService = "consumer-svc",
        Topic = "consumer.inbox",
        EventIds = [asked],
        TypeRenderings = [_anotherBuild],
      });

    var (envelope, _, _) = transport.Published.Single();
    var answer = (OriginPositionsAnswer)JsonSerializer.Deserialize(
      ((Whizbang.Core.Observability.MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(), json.GetTypeInfo(typeof(OriginPositionsAnswer)))!;
    await Assert.That(answer.Positions.Single().EventId).IsEqualTo(asked);
    await Assert.That(answer.Positions.Single().CommitSequence).IsEqualTo(await _sequenceAsync(conn, copy));
  }

  // ── fixture ───────────────────────────────────────────────────────────

  // The origin's own id for the child at the ordinal: the composite's prefix and the ordinal, another rendering's hash.
  private static Guid _originCopy(Guid composite, int ordinal) => CompositeChildIdentity.ForChild(composite, ordinal, STORED);

  // The id a receiver's typed expansion derived before #2266: its versioned assembly-qualified name, hashed as written.
  private static Guid _legacy(Guid composite, int ordinal) => _legacy(composite, ordinal, _versioned);

  private static Guid _legacy(Guid composite, int ordinal, string name) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"whizbang.composite-child.v2\n{composite:N}\n{ordinal}\n{name}"));
    var id = new byte[16];
    composite.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));
    id[8] = (byte)(0x80 | (id[8] & 0x3F));
    id[10] = (byte)(ordinal >> 4);
    id[11] = (byte)(((ordinal & 0x0F) << 4) | (hash[0] & 0x0F));
    Array.Copy(hash, 1, id, 12, 4);
    return new Guid(id, bigEndian: true);
  }

  private static string _metadata(Guid causation) =>
    JsonSerializer.Serialize(new Dictionary<string, object> {
      ["Hops"] = new[] { new Dictionary<string, string> { ["ca"] = causation.ToString("D"), ["ts"] = "2026-11-01T00:00:00Z" } },
    });

  // The first hop names `cause`: the composite in the #2868 fixtures, the inbound command on the shape real origins hold.
  private static async Task<Guid> _writeAsync(NpgsqlConnection conn, Guid id, Guid cause, Guid stream, int version,
      Guid? origin = null, string createdAt = "NOW() - INTERVAL '1 hour'", bool stamped = true, bool scoped = true, bool body = true,
      string type = STORED) {
    var scope = scoped ? "jsonb_build_object('t', 'tenant-a')" : "NULL";
    var sequence = stamped ? "nextval('wh_commit_seq')" : "NULL";
    var bodyRow = body ? "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}'::jsonb, @meta::jsonb);" : string.Empty;
    await _execAsync(conn, $"""
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at, origin_service_id)
      VALUES (@id, @stream, @stream, 'Thing', @type, {scope}, @version, {sequence}, {createdAt}, @origin);
      {bodyRow}
      """, ("id", id), ("stream", stream), ("type", type), ("version", version), ("origin", (object?)origin ?? DBNull.Value),
      ("meta", _metadata(cause)));
    return id;
  }

  private static async Task<List<(Guid EventId, Guid? Causation, string Type, string State, long? Sequence)>> _candidatesAsync(
      NpgsqlConnection conn, params Guid[] asked) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id, causation_id, event_type, state, commit_sequence FROM wh_legacy_composite_child_candidates($1, $2)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = asked });
    cmd.Parameters.AddWithValue(OriginPositionStore.MAX_CANDIDATES_PER_COMPOSITE);
    var rows = new List<(Guid, Guid?, string, string, long?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4)));
    }
    return rows;
  }

  private static async Task<long> _sequenceAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT commit_sequence FROM wh_event_store WHERE event_id = $1";
    cmd.Parameters.AddWithValue(id);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private sealed record PlanNode(string Type, string? Relation, long RowsReturned, long RowsRemoved = 0);

  private static async Task<List<PlanNode>> _plansAsync(NpgsqlConnection conn, Func<Task> body) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_timing = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """);
    conn.Notice += Collect;
    await _execAsync(conn, "BEGIN");
    await body();
    await _execAsync(conn, "ROLLBACK");
    conn.Notice -= Collect;
    await _execAsync(conn, "SET auto_explain.log_min_duration = -1");
    var nodes = new List<PlanNode>();
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      _flatten(document.RootElement.GetProperty("Plan"), nodes);
    }
    return nodes;
  }

  private static void _flatten(JsonElement node, List<PlanNode> nodes) {
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _flatten(child, nodes);
      }
    }
    nodes.Add(new PlanNode(
      node.GetProperty("Node Type").GetString()!,
      node.TryGetProperty("Relation Name", out var relation) ? relation.GetString() : null,
      (long)(node.GetProperty("Actual Rows").GetDouble() * node.GetProperty("Actual Loops").GetDouble()),
      node.TryGetProperty("Rows Removed by Filter", out var removed)
        ? (long)(removed.GetDouble() * node.GetProperty("Actual Loops").GetDouble()) : 0));
  }

  private sealed class Catalog(params Type[] types) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [.. types.Select(t => new MessageTypeCatalogEntry(t, t.FullName!, "event", null))];
  }
}
