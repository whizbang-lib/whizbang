// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2551: no worker or runner orders a stream by id. A message or event id is time-ordered and never a stream position:
/// each work item carries the position its read ranked it at (<c>InboxBatchRow.StreamPosition</c>, an envelope's
/// <c>LocalStreamVersion</c>), and the workers take that order (<c>StreamOrder</c>) or the order the read returned. This
/// reads the source of the workers, the runners, the messaging layer and the drivers, and fails on any sort or
/// comparison of ids, so a new site cannot bring the old rule back.
/// </summary>
/// <remarks>
/// The one fallback allowed is the replay's, for an event that carries neither a version nor a commit sequence, or an
/// origin's event with no origin position (#2379), shared with the receive order the SQL stores
/// (574_ReceivedStreamsAreVersionedInReceiveOrder.sql); it is allowed only in the files that define it, by exact text.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
[Category("Messaging")]
public partial class StreamOrderSourceGuardTests {
  /// <summary>The trees read: every worker, runner, the messaging layer and every driver.</summary>
  private static readonly string[] _trees = [
    "src/Whizbang.Core/Workers", "src/Whizbang.Core/Perspectives", "src/Whizbang.Core/Messaging",
    "src/Whizbang.Data.Postgres", "src/Whizbang.Data.EFCore.Postgres", "src/Whizbang.Data.Dapper.Postgres",
    "src/Whizbang.Data.Dapper.Custom",
    // #2801: the test store and the archive seam read streams too.
    "src/Whizbang.Data.Dapper.Sqlite", "src/Whizbang.Core/Archival",
  ];

  /// <summary>Exact allowed texts, per file, with why each is the documented fallback and not a stream ordered by id.</summary>
  private static readonly (string File, string Text, string Reason)[] _allowed = [
    ("ReplayEventOrder.cs", "OrderBy(static e => e.MessageId.Value.ToString(\"D\"), StringComparer.Ordinal)",
      "the replay's fallback for a batch with an event that carries neither a version nor a commit sequence"),
    ("LastInReplayOrder.cs", "envelope.MessageId.Value.ToString(\"D\"), _byId.MessageId.Value.ToString(\"D\")",
      "the same fallback, computed without materializing the stream"),
    ("LastInReplayOrder.cs", "envelope.MessageId.Value.ToString(\"D\"), current.MessageId.Value.ToString(\"D\")",
      "the replay's tie-break within equal keys (ReplayEventOrder.TieBreak), never reached for versioned events"),
    ("InMemoryEventStore.cs", "(anchor is not null ? e.Version > anchor.Version : e.EventId.CompareTo(fromEventId.Value) > 0)",
      "an anchor the stream does not hold has no position in it; compared by id, as the Postgres stores read it (#2379)"),
    ("InMemoryEventStore.cs", "(after is not null ? e.Version > after.Version : e.EventId.CompareTo(afterEventId.Value) > 0)",
      "the same: a lower checkpoint the stream does not hold (#2381)"),
    ("InMemoryEventStore.cs", "(upTo is not null ? e.Version <= upTo.Version : e.EventId.CompareTo(upToEventId) <= 0)",
      "the same: an upper checkpoint the stream does not hold (#2381)"),
    ("CollectiveReplayApplier.cs", "legacyCollectives.OrderBy(static e => e.MessageId.Value.ToString(\"D\"), StringComparer.Ordinal)",
      "collectives of different streams share no stream position; one applied before stamping is placed by id (#2449), the "
      + "replay's fallback (a stamped one folds at its stamp, #3028)"),
    ("CollectiveReplayStart.cs", ": collective.EventId.CompareTo(after) > 0;",
      "a collective or a start with no commit sequence (unstamped) has no position across streams: the replay's fallback"),
    // #2801: an id compared or ordered in the SQL a driver sends, and a record's id compared in a LINQ query.
    ("EFCoreEventStore.cs", "(!anchor.Any() && e.Id.CompareTo(fromEventId) > 0)",
      "an anchor the stream does not hold has no position in it; compared by id, as InMemoryEventStore does (#2379)"),
    ("EFCoreEventStore.cs", "(!upTo.Any() && e.Id.CompareTo(upToEventId) <= 0)",
      "the same: an upper checkpoint the stream does not hold (#2381)"),
    ("DapperPostgresEventStore.cs", "es.event_id > @FromEventId)",
      "the COALESCE fallback for a starting event the stream does not hold: after its version when it holds it (#2379, #2801)"),
    ("DapperPostgresEventStore.cs", "es.event_id > @AfterEventId))",
      "the same fallback for a lower checkpoint the stream does not hold (#2381)"),
    ("DapperPostgresEventStore.cs", "es.event_id <= @UpToEventId))",
      "the same fallback for an upper checkpoint the stream does not hold (#2381)"),
    ("ArchivedStreamHistorySql.cs", "e.event_id < {before}",
      "the COALESCE fallback for an event the stream does not hold: before its version when it holds it (#2801)"),
    ("ArchiveAwareEventStoreDecorator.cs", "archived.Where(e => e.MessageId.Value.CompareTo(upToEventId) <= 0)",
      "an upper checkpoint neither the archive nor the hot store holds has no position; compared by id (#2381)"),
    ("PostgresFanoutChildRefiler.cs", "es.event_id > $1",
      "keyset paging over flagged rows of every stream: a page boundary, never a stream position"),
    ("PostgresFanoutChildRefiler.cs", "ORDER BY es.event_id LIMIT $2",
      "the same keyset page's order"),
    // #2962: a composite's children put in the order of the ordinal field their derived ids carry (bits 80 to 91), matched
    // rank by rank against the origin's copies under the same composite prefix: a child's place in its composite, never a
    // stream position.
    ("LegacyCompositeChildIds.cs", ".OrderBy(h => _ordinalField(h.EventId))",
      "the receiver's children of one composite in the order of their ordinal field, compared rank by rank (#2962)"),
    ("LegacyCompositeChildIds.cs", ".OrderBy(c => _ordinalField(c.EventId))",
      "the origin's copies of one composite in the order of their ordinal field, compared rank by rank (#2962)"),
  ];

  // A sort keyed on an id, an id comparison, or the retired helper.
  // #2801: and a record's id compared (e.Id.CompareTo), or an id ordered or compared in SQL a driver sends.
  [GeneratedRegex(@"\bId\.CompareTo\s*\(|ORDER BY\s+(?:\w+\.)?(?:event_id|message_id)\b|\b(?:event_id|message_id)\s*[<>]=?\s*[@$:{]|\bOrderByMessageId\s*\(|\b(?:OrderBy|OrderByDescending|ThenBy|ThenByDescending|Sort)\s*\([^;]*?\b(?:MessageId|EventId)\b|\b(?:MessageId|EventId)(?:\.Value)?\.CompareTo\s*\(|\bstring\.CompareOrdinal\s*\([^;]*?\b(?:MessageId|EventId)\b")]
  private static partial Regex _idOrder();

  [Test]
  public async Task NoWorkerRunnerOrDriver_OrdersAStreamById_OutsideTheReplaysFallbackAsync() {
    var root = _findRepoRoot();
    var files = _trees.SelectMany(t => Directory.EnumerateFiles(Path.Combine(root, t), "*.cs", SearchOption.AllDirectories))
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .ToList();
    await Assert.That(files.Select(Path.GetFileName)).Contains("ReplayEventOrder.cs")
      .Because("precondition: the scan reads the runners, or it is not reading what it guards");
    await Assert.That(files.Select(Path.GetFileName)).Contains("InboxDrainWorker.cs");

    var findings = new List<(string File, string Text)>();
    foreach (var file in files) {
      findings.AddRange(_findings(Path.GetFileName(file), await File.ReadAllLinesAsync(file)));
    }

    var offenders = findings.Where(f => !_isAllowed(f)).Select(f => $"{f.File}: {f.Text}").ToList();
    var stale = _allowed.Where(a => !findings.Any(f => f.File == a.File && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(a => $"{a.File}: {a.Text}").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("these order a stream by id; take the position the work item carries (StreamOrder) or the order the read "
        + "returned: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheGuard_FlagsEachWayOfOrderingById_AndPassesAPositionOrderAndACommentAsync() {
    string[] probe = [
      "var a = rows.OrderByMessageId().ToList();",
      "var b = rows.OrderBy(r => r.MessageId).ToList();",
      "var c = events.OrderBy(e => e.LocalCommitSequence).ThenBy(e => e.MessageId.Value.ToString()).ToList();",
      "Array.Sort(array, static (x, y) => x.MessageId.CompareTo(y.MessageId));",
      "var d = x.EventId.CompareTo(y.EventId) < 0;",
      "var e = rows.OrderBy(r => r.StreamPosition).ToList();",
      "// rows.OrderByMessageId() is how the old rule read",
      "var f = events.OrderBy(e => e.LocalStreamVersion).ToList();",
      "  .Where(e => e.StreamId == streamId && e.Id.CompareTo(fromEventId.Value) > 0)",
      "  WHERE es.stream_id = @StreamId AND es.event_id > @FromEventId ORDER BY es.event_id",
      "  ORDER BY es.version, es.event_id",
    ];

    var flagged = _findings("Probe.cs", probe).Select(f => f.Text.Trim()).ToList();

    await Assert.That(flagged).IsEquivalentTo([probe[0], probe[1], probe[2], probe[3], probe[4], probe[8].Trim(), probe[9].Trim()],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the retired helper, a sort keyed on an id, an id tie-break, an id comparison, a record's id compared and "
        + "SQL ordering or comparing ids are each flagged; a sort by stream position or version, SQL ordered by version "
        + "with the id after it, and a comment, are not");
  }

  private static bool _isAllowed((string File, string Text) finding) =>
    _allowed.Any(a => a.File == finding.File && finding.Text.Contains(a.Text, StringComparison.Ordinal));

  private static IEnumerable<(string File, string Text)> _findings(string file, IReadOnlyList<string> lines) {
    foreach (var line in lines) {
      var trimmed = line.TrimStart();
      if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*')) {
        continue;
      }
      if (_idOrder().IsMatch(line)) {
        yield return (file, line);
      }
    }
  }

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
        return dir;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate whizbang repo root from AppContext.BaseDirectory");
  }
}
