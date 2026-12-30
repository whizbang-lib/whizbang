// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3242: a legacy composite child held beside the origin's positioned copy of the same child (same stream, composite
/// prefix, ordinal field and type) is a duplicate whatever its body, once the rest of its composite is settled. The
/// identification, the #2818 rule and the cleanup's selection read the one predicate. An exclusion or a placement under a
/// composite makes its other children waiting on unknown answers due at once, and the upgrade asks every such child again
/// at once, once.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1552_ALegacyChildIsADuplicateByStructure.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  private const string UPGRADE_1552 = "1552_ALegacyChildIsADuplicateByStructure";

  // Where the fill places the sibling: the origin's position of its copy.
  private static readonly long[] _siblingPlacedAt = [4_100];

  // The origin's stored body and the receiver's rendering of the same child: the fields the origin stamps at store time differ.
  private const string ORIGIN_BODY =
    """{"step": 1, "note": "x", "accountId": "6b1f0c1e-0000-7000-8000-00000000a001", "originatingService": "origin-svc", "sentAt": "2026-01-15T09:00:00.0000000+00:00"}""";
  private const string RECEIVER_BODY =
    """{"step": 1, "note": "x", "originatingService": "", "sentAt": "2026-01-15T09:00:00.0047000+00:00"}""";

  [Test]
  [Arguments("the same child with another body", "eligible_duplicate")]
  [Arguments("the same prefix and type at another ordinal", "waiting")]
  [Arguments("the same ordinal and another type", "waiting")]
  [Arguments("the origin's copy in another stream", "waiting")]
  [Arguments("the origin's copy unpositioned", "waiting")]
  [Arguments("the origin's copy from another origin", "waiting")]
  [Arguments("a sibling held unplaced, the null-gap shape", "waiting")]
  [Arguments("a sibling placed", "eligible_duplicate")]
  [Arguments("a sibling that is itself a duplicate", "eligible_duplicate")]
  [Arguments("a sibling excluded", "eligible_duplicate")]
  public async Task AChildBesideTheOriginsCopyOfTheSameChild_IsADuplicateByStructure_ForTheReportTheRuleAndTheCleanupAlikeAsync(
      string shape, string state) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var child = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, RECEIVER_BODY);
    _ = await _originChildAsync(conn,
      shape == "the origin's copy from another origin" ? TrackedGuid.New().Value : origin, composite,
      shape == "the same prefix and type at another ordinal" ? 2 : 1,
      shape == "the origin's copy in another stream" ? TrackedGuid.New().Value : stream,
      shape == "the origin's copy unpositioned" ? null : 4_200,
      shape == "the same ordinal and another type" ? OTHER_TYPE : TYPE);
    switch (shape) {
      case "a sibling held unplaced, the null-gap shape":
        // [null, B, C]: the origin numbered C at 1, where the receiver holds B; the receiver's C, at 2, has no twin.
        _ = await _legacyChildAsync(conn, origin, composite, 2, stream, sequence: null, BODY);
        break;
      case "a sibling placed":
        _ = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: 4_100, BODY);
        break;
      case "a sibling that is itself a duplicate":
        _ = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY);
        _ = await _originChildAsync(conn, origin, composite, 0, stream, 4_100, TYPE);
        break;
      case "a sibling excluded":
        await _excludeByRuleAsync(conn, await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY));
        break;
      default:
        break;
    }
    var duplicate = state == "eligible_duplicate";

    var reported = (await _identifyAsync(conn, origin, 100, 5)).Single(r => r.Sample.Contains(child)).State;
    var selection = JsonSerializer.Serialize(new { originServiceId = origin, unresolved = LEGACY_DUPLICATES });
    var selected = (await _walkAsync(conn, selection, limit: 10)).SelectMany(b => b).Contains(child);
    await _executeAsync(conn, "INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) VALUES ($1, $2, $3, 2)",
      child, origin, _now);
    var excluded = (await _listAsync(conn,
      "SELECT event_id FROM wh_origin_position_resolve_unknown($1, $2, 3, 'receiver-svc', $3) WHERE excluded",
      origin, new[] { child }, _now)).Contains(child);

    await Assert.That(reported).IsEqualTo(state).Because(shape);
    await Assert.That(selected).IsEqualTo(duplicate).Because($"{shape}: the cleanup selects exactly what the report names eligible");
    await Assert.That(excluded).IsEqualTo(duplicate).Because($"{shape}: the rule excludes at its bound exactly what the cleanup selects");
  }

  [Test]
  public async Task AnExclusionUnderAComposite_MakesItsChildrenWaitingOnUnknownAnswersDueAtOnce_AndTheNextAskAsksThemAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var first = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY);
    var duplicate = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, RECEIVER_BODY);
    var last = await _legacyChildAsync(conn, origin, composite, 2, stream, sequence: null, BODY);
    var elsewhere = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT id, $2, $3, 2 FROM unnest($1::uuid[]) AS id
      """, new[] { first, duplicate, last, elsewhere }, origin, _now);
    // A walk that ended its lap and waits a month for the next: only a wake makes it walk now.
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_walk (origin_service_id, next_lap_at, updated_at) VALUES ($1, $2 + INTERVAL '30 days', $2)
      """, origin, _now);

    await _executeAsync(conn, "SELECT count(*) FROM wh_integrity_exclude($1, 'an operator excluded it', 'operator', NULL, 'receiver-svc', $2)",
      new[] { duplicate }, _now);
    var asked = await _listAsync(conn, """
      SELECT unnest(event_ids) FROM wh_origin_position_ask(10, INTERVAL '30 minutes', $1, INTERVAL '1 day', 100, 3, 2.0)
      """, _now.AddMinutes(1));

    await Assert.That(asked).IsEquivalentTo([first, last])
      .Because("the composite's children waiting on unknown answers are asked on the next cycle, not after their backoff; "
               + "another composite's child keeps its backoff, and the walk parked a month out woke");
  }

  [Test]
  public async Task APlacementUnderAComposite_MakesItsDuplicateDueAtOnce_AndTheRuleExcludesItOnTheNextAnswerAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var sibling = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY);
    var duplicate = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, RECEIVER_BODY);
    var siblingsCopy = CompositeChildIdentity.ForChild(composite, 0, TYPE);
    _ = await _originChildAsync(conn, origin, composite, 1, stream, 4_200, TYPE);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $2, $3, 3, $3)
      """, duplicate, origin, _now);
    var before = await _identifyAsync(conn, origin, 100, 5);

    // The fill places the sibling at the origin's copy and records the origin's id, in one transaction.
    await _executeAsync(conn, "UPDATE wh_event_store SET origin_commit_sequence = 4100 WHERE event_id = $1", sibling);
    await _executeAsync(conn, "SELECT wh_record_placed_child_origin_ids($1, $2, $3, $4, $5)",
      origin, new[] { sibling }, new[] { siblingsCopy }, _siblingPlacedAt, _now);
    var due = await _listAsync(conn, "SELECT event_id FROM wh_origin_position_unknown WHERE recorded_at = '-infinity'");
    var excluded = await _listAsync(conn,
      "SELECT event_id FROM wh_origin_position_resolve_unknown($1, $2, 3, 'receiver-svc', $3) WHERE excluded",
      origin, new[] { duplicate }, _now);

    await Assert.That(before.Single(r => r.Sample.Contains(duplicate)).State).IsEqualTo("awaiting_operator")
      .Because("while its sibling is held unplaced, the composite may not correspond, so the escalated duplicate is not judged "
               + "by structure and still awaits an operator");
    await Assert.That(due).IsEquivalentTo([duplicate]).Because("its composite's settlement changed, so it is asked again at once");
    await Assert.That(excluded).IsEquivalentTo([duplicate]).Because("with its sibling placed, the next answer past the bound excludes it");
  }

  [Test]
  public async Task TheUpgrade_AsksEveryLegacyChildBesideItsTwinAndItsCompositesWaitingChildrenAgainAtOnce_OnceAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var sibling = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY);
    var duplicate = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, RECEIVER_BODY);
    _ = await _originChildAsync(conn, origin, composite, 1, stream, 4_200, TYPE);
    var noTwin = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $4, $5, 3, $5), ($2, $4, $5, 1, NULL), ($3, $4, $5, 3, $5)
      """, duplicate, sibling, noTwin, origin, _now);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_walk (origin_service_id, next_lap_at, parked_lo, parked_hi, parked_count, updated_at)
      VALUES ($1, $2 + INTERVAL '30 days', 1, 2, 3, $2)
      """, origin, _now);
    await _executeAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'legacy_duplicates_by_structure_asked_again'");

    await _applyMigrationAsync(conn, UPGRADE_1552);
    var due = await _listAsync(conn, "SELECT event_id FROM wh_origin_position_unknown WHERE recorded_at = '-infinity'");
    var woke = await _listAsync(conn,
      "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL AND parked_count IS NULL");
    var marker = await _listTextAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'legacy_duplicates_by_structure_asked_again'");
    await _executeAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = $1", _now);
    await _applyMigrationAsync(conn, UPGRADE_1552);
    var dueAgain = await _listAsync(conn, "SELECT event_id FROM wh_origin_position_unknown WHERE recorded_at = '-infinity'");

    await Assert.That(due).IsEquivalentTo([duplicate, sibling])
      .Because("the escalated duplicate and its composite's waiting child are asked again at once; a child with no twin keeps its backoff");
    await Assert.That(woke).IsEquivalentTo([origin]);
    await Assert.That(marker).IsEquivalentTo(["2"]).Because("the marker says how many rows the upgrade made due");
    await Assert.That(dueAgain).IsEmpty().Because("once: a re-run of the file finds its marker");
  }

  // ── fixture ──

  /// <summary>The receiver's legacy copy of a composite's child, held in <paramref name="stream"/>, positioned only when placed.</summary>
  private static async Task<Guid> _legacyChildAsync(NpgsqlConnection conn, Guid origin, Guid composite, int ordinal, Guid stream,
      long? sequence, string body) {
    await _boundaryAsync(conn);
    var id = EraFixtures.LegacyChildId(composite, ordinal, OLDER_RENDERING);
    return await _storeAsync(conn, id, origin, stream, ordinal + 1, sequence, TENANT, TYPE, body, COMPOSITE_CHILD,
      metadata: LineageHop(composite));
  }

  /// <summary>The origin's copy of a composite's child under the id it derived, in <paramref name="stream"/>.</summary>
  private static Task<Guid> _originChildAsync(NpgsqlConnection conn, Guid origin, Guid composite, int ordinal, Guid stream,
      long? sequence, string type) =>
    _storeAsync(conn, CompositeChildIdentity.ForChild(composite, ordinal, type), origin, stream, 10 + ordinal, sequence, TENANT, type,
      ORIGIN_BODY, COMPOSITE_CHILD);

  private static async Task _applyMigrationAsync(NpgsqlConnection conn, string name) {
    var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      $"Whizbang.Data.Postgres.Migrations.{name}.sql") ?? throw new InvalidOperationException($"{name} is not embedded");
    using var reader = new StreamReader(stream);
    await _executeAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
  }

  private static async Task<List<string>> _listTextAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = _command(conn, sql, []);
    List<string> values = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      values.Add(reader.GetString(0));
    }
    return values;
  }
}
