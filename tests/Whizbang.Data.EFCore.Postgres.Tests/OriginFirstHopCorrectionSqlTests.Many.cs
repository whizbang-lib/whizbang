// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the correction reads a batch's first hops together (<c>_wh_first_hop_known_origins</c>, migration 1325), while
/// the per-row callers keep the one-row rule (<c>_wh_first_hop_known_origin</c>, 985). Two functions hold one rule, so this
/// test holds them to the same answer for every shape a stored row's first hop takes: the hop's own name in either form,
/// the route its route id names, the staged form, a name two known services share, a fan-out child each way it may count
/// or not, and a blank name that hides a staged one.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1325_AnOriginCorrectionBatchReadsItsFirstHopsTogether.sql</code-under-test>
public partial class OriginFirstHopCorrectionSqlTests {
  private const int FAN_OUT_CHILD = 4;
  private const int ANSWERED_BY_WRITER = 512;

  [Test]
  public async Task FirstHopKnownOrigins_AnswerAsTheOneRowRuleDoes_ForEveryShapeOfRowAsync() {
    await using var conn = await _openAsync();
    var shared = TrackedGuid.New().Value;
    await _knownAsync(conn, _writer, "writer-svc");
    await _knownAsync(conn, _relay, "  Relay-Svc ");
    await _knownAsync(conn, _owner, "shared-svc");
    await _execAsync(conn, "SELECT * FROM wh_integrity_record_domain_claims(@owner, 'shared-svc', NULL, @domains)",
      ("owner", shared), ("domains", _billingDomain));
    var route = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_routes (route_id, event_type, hops, first_seen, last_seen)
      VALUES (@route, 'App.Contracts.Orders.Placed', '[{"sn": "writer-svc"}]'::jsonb, NOW(), NOW())
      """, ("route", route));

    var cases = new List<(string Shape, Guid Id, string? Metadata, int Flags, Guid? Origin, Guid? Expected)>();
    void Add(string shape, string? metadata, int flags, Guid? origin, Guid? expected, Guid? id = null) =>
      cases.Add((shape, id ?? TrackedGuid.New().Value, metadata, flags, origin, expected));

    Add("the hop's own name", """{"Hops": [{"si": {"sn": "writer-svc"}}]}""", 0, _owner, _writer);
    Add("the legacy name, under hops, in another case", """{"hops": [{"ServiceInstance": {"ServiceName": "relay-svc"}}]}""", 0, _owner, _relay);
    Add("the route its route id names", $$"""{"Hops": [{}], "rid": "{{route}}"}""", 0, _owner, _writer);
    var staged = TrackedGuid.New().Value;
    Add("the staged form", """{"Hops": [{}]}""", 0, _owner, _relay, staged);
    var stagedBare = TrackedGuid.New().Value;
    Add("no body, the staged form", null, 0, _owner, _relay, stagedBare);
    var stagedBadRoute = TrackedGuid.New().Value;
    Add("a route id that is no id, then the staged form", """{"Hops": [{}], "rid": "not-an-id"}""", 0, _owner, _relay, stagedBadRoute);
    var stagedBlank = TrackedGuid.New().Value;
    Add("a blank name hides the staged one", """{"Hops": [{"si": {"sn": "  "}}]}""", 0, _owner, null, stagedBlank);
    Add("nothing anywhere", null, 0, _owner, null);
    Add("a name no known service has", """{"Hops": [{"si": {"sn": "nobody"}}]}""", 0, _owner, null);
    Add("a name two known services share", """{"Hops": [{"si": {"sn": "shared-svc"}}]}""", 0, _owner, null);
    Add("a carried fan-out child", """{"Hops": [{"si": {"sn": "writer-svc"}, "ca": "00000000-0000-0000-0000-000000000000"}]}""",
      FAN_OUT_CHILD, _owner, null);
    Add("a fan-out child its writer answered", """{"Hops": [{"si": {"sn": "writer-svc"}}]}""",
      FAN_OUT_CHILD | ANSWERED_BY_WRITER, _owner, _writer);
    var derived = TrackedGuid.New().Value;
    Add("a fan-out child derived from its causation", $$"""{"Hops": [{"si": {"sn": "writer-svc"}, "ca": "{{derived}}"}]}""",
      FAN_OUT_CHILD, _owner, _writer, derived);
    var disowned = TrackedGuid.New().Value;
    Add("a fan-out child its current origin disowned", """{"Hops": [{"si": {"sn": "writer-svc"}}]}""", FAN_OUT_CHILD, _relay, _writer, disowned);
    var disownedElsewhere = TrackedGuid.New().Value;
    Add("a fan-out child another origin disowned", """{"Hops": [{"si": {"sn": "writer-svc"}}]}""", FAN_OUT_CHILD, _owner, null, disownedElsewhere);
    Add("a fan-out child with no current origin", """{"Hops": [{"si": {"sn": "writer-svc"}}]}""", FAN_OUT_CHILD, null, null);

    foreach (var id in new[] { staged, stagedBare, stagedBadRoute, stagedBlank }) {
      await _execAsync(conn, """
        INSERT INTO wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
        VALUES (@id, NOW(), gen_random_uuid(), 'App.Contracts.Orders.Placed', '{"Hops": [{"si": {"sn": "relay-svc"}}]}'::jsonb)
        """, ("id", id));
    }
    await _execAsync(conn, "INSERT INTO wh_origin_position_unknown (event_id, origin_service_id) VALUES (@a, @relay), (@b, @relay)",
      ("a", disowned), ("b", disownedElsewhere), ("relay", _relay));

    var answers = await _firstHopBothWaysAsync(conn, cases);

    await Assert.That(answers.Select(a => a.Many)).IsEquivalentTo(answers.Select(a => a.One), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the many-row rule answers each row as the one-row rule does: "
        + string.Join("; ", answers.Select((a, i) => $"{cases[i].Shape}: one {a.One}, many {a.Many}")));
    await Assert.That(answers.Select(a => a.Many)).IsEquivalentTo(cases.Select(c => c.Expected), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("and each shape answers as 985's rule says: "
        + string.Join("; ", answers.Select((a, i) => $"{cases[i].Shape}: {a.Many}, expected {cases[i].Expected}")));
  }

  // Each case through the one-row rule, row by row, and through the many-row rule, once for all of them.
  private static async Task<List<(Guid? One, Guid? Many)>> _firstHopBothWaysAsync(
      NpgsqlConnection conn, List<(string Shape, Guid Id, string? Metadata, int Flags, Guid? Origin, Guid? Expected)> cases) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT _wh_first_hop_known_origin(c.id, c.meta, c.flags, c.origin), m.origin_service_id
      FROM unnest($1::uuid[], $2::jsonb[], $3::int[], $4::uuid[]) WITH ORDINALITY AS c(id, meta, flags, origin, ord)
      LEFT JOIN _wh_first_hop_known_origins($1, $2, $3, $4) m ON m.event_id = c.id
      ORDER BY c.ord
      """;
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = cases.Select(c => c.Id).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb, Value = cases.Select(c => c.Metadata).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = cases.Select(c => c.Flags).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = cases.Select(c => c.Origin).ToArray() });
    var answers = new List<(Guid?, Guid?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      answers.Add((reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
    }
    return answers;
  }
}
