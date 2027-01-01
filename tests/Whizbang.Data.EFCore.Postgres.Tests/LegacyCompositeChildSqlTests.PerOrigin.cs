// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3267: the identification of legacy composite children reads each origin to its own bound, so one origin's rows never
/// hide another's, and says per origin whether its read stopped there; and it names an event a legacy composite child only
/// by the structure a composite leaves, never by the time its id embeds alone: another event held or archived under its
/// composite prefix (a sibling, a twin or the composite), or a first hop whose cause is the composite it carries the prefix
/// of. An event held under an older id with none of that (a stream the origin purged before it kept positions, a lone
/// event) is no child; once the origin answered it unknown it is reported under a state of its own.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1577_TheLegacyChildrenReportReadsEachOriginAndNamesAChildByItsStructure.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  private const string SIBLING_TYPE = "Contracts.SiblingRecorded, Contracts";
  private const string ARCHIVED_TYPE = "Contracts.ArchivedSiblingRecorded, Contracts";

  [Test]
  public async Task Identify_AnEventWithNoCompositeStructure_IsNoLegacyChild_AndOneTheOriginAnsweredUnknownIsReportedApartAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _boundaryAsync(conn);
    // Held under ids older than the boundary, each alone under its composite prefix, each first hop naming an unrelated cause:
    // the events of streams the origin purged before it kept positions.
    var lone = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), origin, TrackedGuid.New().Value, 1, null, TENANT,
      metadata: LineageHop(TrackedGuid.New().Value));
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddMinutes(2)), origin, TrackedGuid.New().Value, 1, null, TENANT,
      type: OTHER_TYPE);
    // Two children of one composite, held with no hops: each is the other's sibling under the prefix.
    var composite = Guid.CreateVersion7(_legacyAt.AddMinutes(3));
    var siblingA = await _storeAsync(conn, EraFixtures.LegacyChildId(composite, 0, OLDER_RENDERING), origin, TrackedGuid.New().Value, 1,
      null, TENANT, SIBLING_TYPE, flags: COMPOSITE_CHILD);
    var siblingB = await _storeAsync(conn, EraFixtures.LegacyChildId(composite, 1, OLDER_RENDERING), origin, TrackedGuid.New().Value, 1,
      null, TENANT, SIBLING_TYPE, flags: COMPOSITE_CHILD);
    // A child whose only sibling this service keeps is archived.
    var archivedComposite = Guid.CreateVersion7(_legacyAt.AddMinutes(4));
    var archivedSiblingOf = await _storeAsync(conn, EraFixtures.LegacyChildId(archivedComposite, 0, OLDER_RENDERING), origin,
      TrackedGuid.New().Value, 1, null, TENANT, ARCHIVED_TYPE, flags: COMPOSITE_CHILD);
    await _executeAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at, commit_sequence, origin_service_id)
      VALUES ($1, $2, $3, '{}'::jsonb, '{}'::jsonb, NULL, 1, $4, 5, $5)
      """, EraFixtures.LegacyChildId(archivedComposite, 1, OLDER_RENDERING), TrackedGuid.New().Value, ARCHIVED_TYPE, _legacyAt, origin);
    // A lone child whose first hop names the composite it was expanded from.
    var named = await _legacyAsync(conn, origin, TENANT, ordinal: 5);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $4, $5, 3, $5), ($2, $4, $5, 3, $5), ($3, $4, $5, 1, NULL)
      """, lone, named.Id, siblingA, origin, _now);

    var rows = await _identifyAsync(conn, origin, 100, 5);

    await Assert.That(rows.ConvertAll(r => r.Key)).IsEquivalentTo([
      $"{origin}|{TENANT}|{TYPE}|awaiting_operator|1|{named.Id}|False",
      $"{origin}|{TENANT}|{TYPE}|unknown_to_origin|1|{lone}|False",
      $"{origin}|{TENANT}|{SIBLING_TYPE}|waiting|2|{string.Join(",", new[] { siblingA, siblingB }.OrderBy(g => g.ToString(), StringComparer.Ordinal))}|False",
      $"{origin}|{TENANT}|{ARCHIVED_TYPE}|waiting|1|{archivedSiblingOf}|False",
    ]).Because("a sibling held or archived under the composite prefix, or a first hop naming the composite, is a composite's "
               + "structure; an event with none is no legacy child whatever time its id embeds: the origin answered it unknown, "
               + "so it is reported apart, never as a legacy child awaiting an operator, and one never asked is not reported");
  }

  [Test]
  public async Task Identify_EachOriginReadsToItsOwnBound_AndSaysWhetherItsOwnReadStoppedThereAsync() {
    await using var conn = await _openAsync();
    var first = new Guid("00000000-0000-7000-8000-000000000001");
    var second = new Guid("00000000-0000-7000-8000-000000000002");
    var third = new Guid("00000000-0000-7000-8000-000000000003");
    foreach (var (origin, children, from) in new[] { (first, 3, 0), (second, 3, 10), (third, 1, 20) }) {
      for (var k = 0; k < children; k++) {
        _ = await _legacyAsync(conn, origin, TENANT, ordinal: from + k);
      }
    }
    // An origin whose held rows are no legacy children: its read stops at the bound with nothing to classify.
    var currentOrigin = new Guid("00000000-0000-7000-8000-000000000004");
    for (var k = 0; k < 3; k++) {
      _ = await _storeAsync(conn, Guid.CreateVersion7(_currentAt.AddMinutes(k)), currentOrigin, TrackedGuid.New().Value, 1, null, TENANT,
        flags: COMPOSITE_CHILD);
    }

    var rows = await _identifyAsync(conn, null, 2, 5);

    await Assert.That(rows.ConvertAll(r => $"{r.Origin}|{r.State}|{r.Count}|{r.Truncated}")).IsEquivalentTo([
      $"{first}|waiting|2|True",
      $"{second}|waiting|2|True",
      $"{third}|waiting|1|False",
      $"{currentOrigin}||0|True",
    ]).Because("the bound is each origin's own: the first origin in the read's order never takes the second's rows, each "
               + "origin says whether its own read stopped at the bound, and one whose read stopped with nothing to classify "
               + "still names itself, so an empty answer for it is never taken for a complete one");
  }
}
