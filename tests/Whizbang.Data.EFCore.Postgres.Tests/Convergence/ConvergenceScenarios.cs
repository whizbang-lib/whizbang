// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A convergence scenario (#3010): a pair built, from synthetic data through real types, into a shape a deployed pair was
/// found in. Every scenario asserts that the pair converges (<see cref="ConvergenceVerdict.Converges"/>): sealed to the
/// origin's head, nothing sealed over, liveness clean. One whose fixes have not landed is red, by the owner's decision, and
/// turns green with them.
/// </summary>
/// <param name="Name">The shape, never a service's name.</param>
/// <param name="Issues">The issues whose fixes make it converge.</param>
/// <param name="FailsTodayBecause">What the harness reports while those fixes are missing.</param>
/// <param name="BuildAsync">Provisions the pair over the test's store.</param>
internal sealed record ConvergenceScenario(
    string Name, string Issues, string FailsTodayBecause,
    Func<string, DbContextOptions<WorkCoordinationDbContext>, Task<ConvergencePair>> BuildAsync) {
  /// <inheritdoc />
  public override string ToString() => Name;
}

/// <summary>
/// The first scenario set (#3010): one scenario per shape the stuck deployed pairs are in, and the wedged-inbox shape of
/// #3007. Each is built from synthetic data that reproduces the real shape's rows.
/// </summary>
internal static class ConvergenceScenarios {
  private const long WIDTH = 10;

  /// <summary>Every scenario, by name.</summary>
  public static IReadOnlyList<ConvergenceScenario> All { get; } = [
    new("purged-before-positions-kept", "#2967, #2979, #3014, #3015, #3016",
      "the held event is escalated to an operator in more than one cycle before it is placed (#3015); since #3014 the seal "
      + "no longer passes it unplaced",
      PurgedBeforePositionsKeptAsync),
    new("legacy-children-beside-an-excluded-duplicate", "#2962, #2991, #3015, #3016",
      "the held set names the excluded duplicate, so the composite's children stay unplaced (#2991 a)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: true)),
    new("legacy-children-placed-under-their-legacy-ids", "#2962, #2991, #3015, #3016",
      "the children are placed at the origin's positions but fold under their legacy ids (#2991 b)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: false)),
    new("stream-archived-before-its-history-arrived", "#2993, #3016",
      "the repair is refused by the archived stream, given up, re-armed and given up again (#2993)",
      StreamArchivedBeforeItsHistoryArrivedAsync),
    new("stream-archived-after-its-carried-detail-rolled-off", "#2993, #3037",
      "the restore folds the stream's events into its bucket a second time and leaves them in their epochs' removed part, "
      + "so the type fold of the sealed epoch mismatches while every stream matches: the drill-down names no stream (#3037)",
      StreamArchivedAfterItsCarriedDetailRolledOffAsync),
    new("stream-the-origin-archived-to-objects-before-the-consumer-received-it", "#3034",
      "the origin's stream-level window leaves out the history only its object store holds, so the drill-down names no stream (#3034)",
      (cs, o) => StreamTheOriginArchivedToObjectsAsync(cs, o, rolledOff: false)),
    new("stream-the-origin-archived-to-objects-after-its-carried-detail-rolled-off", "#3034, #3037",
      "the origin counts an object-archived stream only when its indexed positions equal the carried count, which a roll-off "
      + "clears, so its window leaves the stream out and the drill-down names no stream",
      (cs, o) => StreamTheOriginArchivedToObjectsAsync(cs, o, rolledOff: true)),
    new("stream-whose-prefix-the-consumer-truncated-with-its-archive", "#3054",
      "the consumer's truncate archives the prefix without its origin or position, so nothing that reads its archive by origin "
      + "finds the two events: the repair of them is refused below the cut, and the seal passes events the consumer holds "
      + "nowhere an audit can count them",
      (cs, o) => StreamWhosePrefixWasTruncatedWithItsArchiveAsync(cs, o, onOrigin: false)),
    new("stream-whose-prefix-the-origin-truncated-with-its-archive", "#3054",
      "the origin's truncate archives the prefix without its position, so its window leaves the prefix out: the consumer's "
      + "copies read as unknown to the origin, the event it never received is never named, and the drill-down repeats",
      (cs, o) => StreamWhosePrefixWasTruncatedWithItsArchiveAsync(cs, o, onOrigin: true)),
    new("seal-re-answer-older-than-the-deduplication-window", "#3007",
      "thousands of redelivered events the consumer already stored become dispatchable inbox work (#3007 a)",
      SealReAnswerAtVolumeAsync),
    new("seal-re-answer-at-a-lowered-bulk-threshold", "#3007",
      "the redelivered history the consumer already stored becomes dispatchable inbox work (#3007 a); the small shape, "
      + "with the bulk threshold lowered to its one missing event",
      SealReAnswerOlderThanTheDeduplicationWindowAsync),
  ];

  /// <summary>
  /// An origin purged short-lived item streams by their disposition before it kept per-event positions (before migration
  /// 1175). The consumer had received some of their events without the origin's position. One such event lies between
  /// positioned neighbours inside one epoch, so verification can place it; another's neighbours span two epochs, as an item
  /// stream that lived across an epoch boundary does, and no placement can be verified for it.
  /// </summary>
  public static async Task<ConvergencePair> PurgedBeforePositionsKeptAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<ItemStarted>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    var pair = await ConvergencePair.CreateAsync("purged-before-positions-kept", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var inEpoch = TrackedGuid.New().Value;
    var spanning = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var withoutPosition = new List<Guid>();
    TwoServiceEmit filler(int step) => ConvergenceEmit.Of(fillers, new ItemStarted(fillers, step));
    TwoServiceEmit completed(Guid stream, int step) => ConvergenceEmit.Of(stream, new ItemCompleted(stream, step));

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    delivered.Add(await EraFixtures.EmitAtAsync(h, completed(inEpoch, 1), b + 1));
    withoutPosition.Add(await EraFixtures.EmitAtAsync(h, completed(inEpoch, 2), b + 2));
    delivered.Add(await EraFixtures.EmitAtAsync(h, completed(inEpoch, 3), b + 3));
    await EraFixtures.FillToAsync(h, b + 10, filler, delivered);
    delivered.Add(await EraFixtures.EmitAtAsync(h, completed(spanning, 1), b + 11));
    await EraFixtures.FillToAsync(h, b + 20, filler, delivered);
    withoutPosition.Add(await EraFixtures.EmitAtAsync(h, completed(spanning, 2), b + 21));
    delivered.Add(await EraFixtures.EmitAtAsync(h, completed(spanning, 3), b + 22));
    await EraFixtures.FillToAsync(h, b + 32, filler, delivered);

    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    _ = await h.DeliverAsync(withoutPosition, withSequence: false, withStreamVersion: true);
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, [inEpoch, spanning]);
    return pair;
  }
  /// <summary>
  /// A workflow step's composite emitted three children. The origin stored them under the ids current builds derive, before
  /// the legacy-child boundary, each first hop naming the inbound command. The consumer derived its own ids for them before
  /// #2266, hashing an older build's rendering of the type, and holds them without the origin's position. With
  /// <paramref name="withExcludedDuplicate"/>, the origin's copy of the middle child later reached the consumer through
  /// repair, and the #2818 rule excluded the consumer's legacy copy of it as a duplicate.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool withExcludedDuplicate) {
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    string[] types = [step, ConvergenceEmit.TypeOf<EntryAppended>()];
    var name = withExcludedDuplicate ? "legacy-children-beside-an-excluded-duplicate" : "legacy-children-placed-under-their-legacy-ids";
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);

    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var copies = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k =>
      ConvergenceEmit.Of(stream, new StepRecorded(stream, k), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, k, step)))]);
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);

    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    var held = await EraFixtures.HoldChildrenUnderLegacyIdsAsync(h, command, composite, copies,
      ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65));
    if (withExcludedDuplicate) {
      _ = await h.DeliverAsync([copies[1]], withStreamVersion: true);
      await EraFixtures.ExcludeAsDuplicateByRuleAsync(h, [held[1]]);
    }
    return pair;
  }

  /// <summary>
  /// A long-lived stream of the origin's: the consumer received some of its events, never one in the middle, and archived
  /// the stream before that event's history arrived. Its type refuses appends to an archived stream (the default).
  /// </summary>
  public static async Task<ConvergencePair> StreamArchivedBeforeItsHistoryArrivedAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, stream, _, _) = await _streamWithAGapAsync("stream-archived-before-its-history-arrived", connectionString, options);
    await EraFixtures.ArchiveOnConsumerAsync(pair.Harness, stream);
    return pair;
  }

  /// <summary>
  /// As <see cref="StreamArchivedBeforeItsHistoryArrivedAsync"/>, and the archive is older than the carried detail's resting
  /// period: the maintenance cycle rolled the stream's carried detail off, so its bucket keeps its digest with the detail
  /// cleared, and its epochs keep the removed part (#3037).
  /// </summary>
  public static async Task<ConvergencePair> StreamArchivedAfterItsCarriedDetailRolledOffAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, stream, _, _) = await _streamWithAGapAsync("stream-archived-after-its-carried-detail-rolled-off", connectionString, options);
    await EraFixtures.ArchiveOnConsumerAsync(pair.Harness, stream);
    await EraFixtures.RollOffCarriedDetailAsync(pair.Harness.Consumer, stream);
    return pair;
  }

  /// <summary>
  /// A long-lived stream of the origin's that the consumer received all but one event of, which the origin then archives
  /// whole to its object store, keeping each event's position in the store's index (800). With <paramref name="rolledOff"/>,
  /// the archive is older than the carried detail's resting period, so the origin's roll-off has cleared the stream's
  /// carried detail: the bucket keeps its digest, and still carries what the archive removed (#3037).
  /// </summary>
  public static async Task<ConvergencePair> StreamTheOriginArchivedToObjectsAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool rolledOff) {
    var name = rolledOff
      ? "stream-the-origin-archived-to-objects-after-its-carried-detail-rolled-off"
      : "stream-the-origin-archived-to-objects-before-the-consumer-received-it";
    var (pair, stream, _, _) = await _streamWithAGapAsync(name, connectionString, options, objectArchives: true);
    var status = await pair.Harness.ArchiveWholeStreamAsync(pair.Harness.Origin, stream);
    if (status != Whizbang.Core.Archival.ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"the origin did not archive {stream} to its objects: {status}");
    }
    if (rolledOff) {
      await EraFixtures.RollOffCarriedDetailAsync(pair.Harness.Origin, stream);
    }
    return pair;
  }

  /// <summary>
  /// #3054: the stream of <see cref="_streamWithAGapAsync"/>, whose first two versions one side then truncates with their
  /// archive, through the engine's prefix truncate (<c>wh_truncate_stream_prefix</c> with archive, the path a truncate
  /// takes with no archive store registered and a closed saga run's reclaim always takes). The consumer still lacks the
  /// stream's third event, above the cut.
  /// </summary>
  public static async Task<ConvergencePair> StreamWhosePrefixWasTruncatedWithItsArchiveAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool onOrigin) {
    var name = onOrigin
      ? "stream-whose-prefix-the-origin-truncated-with-its-archive"
      : "stream-whose-prefix-the-consumer-truncated-with-its-archive";
    var (pair, stream, _, _) = await _streamWithAGapAsync(name, connectionString, options);
    var side = onOrigin ? pair.Harness.Origin : pair.Harness.Consumer;
    var truncated = await TwoServiceHarness.CountAsync(side,
      "SELECT count(*) FROM wh_truncate_stream_prefix(@s, 2, true) WHERE truncate_status = 'truncated'", ("s", stream));
    if (truncated != 1) {
      throw new InvalidOperationException($"the {(onOrigin ? "origin" : "consumer")} did not truncate {stream} with its archive");
    }
    return pair;
  }

  /// <summary>
  /// The consumer holds an origin's early history, minus one event it never received, and every deduplication row of that
  /// history is older than the retention window, so the engine purged it. The seal's re-answer for the early range redelivers
  /// the stream.
  /// </summary>
  public static async Task<ConvergencePair> SealReAnswerOlderThanTheDeduplicationWindowAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    // The deployed case was a re-answer thousands of events wide, past the bulk threshold, so the origin redelivered the
    // whole window of the type. The threshold is lowered to the scenario's one missing event to take the same path.
    var (pair, _, delivered, _) = await _streamWithAGapAsync("seal-re-answer-at-a-lowered-bulk-threshold", connectionString,
      options, o => o.BulkBackfillThresholdEvents = 1);
    await EraFixtures.AgeDeduplicationPastRetentionAsync(pair.Harness, delivered);
    return pair;
  }

  /// <summary>
  /// #3007 at the volume it was found at, with the default bulk threshold: an origin's first epoch (4,000 positions) holds
  /// entries of a hundred streams; the consumer stores all but 1,200 of them, more than the bulk threshold, and every
  /// deduplication row of what it stores is past retention. The type's deficit in the window is a bulk backfill, so the
  /// origin redelivers the whole window: thousands of events the consumer already stores.
  /// </summary>
  public static async Task<ConvergencePair> SealReAnswerAtVolumeAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    const long width = 4000;
    const int missingEvery = 3;
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("seal-re-answer-older-than-the-deduplication-window", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)width);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, width);
    Guid[] streams = [.. Enumerable.Range(0, 100).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    var n = 0;
    while (await EraFixtures.OriginHeadAsync(h) < width + 10) {
      emitted.AddRange(await h.EmitAsync([.. Enumerable.Range(0, 400).Select(k => {
        var stream = streams[(n + k) % streams.Length];
        return ConvergenceEmit.Of(stream, new EntryAppended(stream, n + k));
      })]));
      n += 400;
    }
    var missing = emitted.Where((_, i) => i % missingEvery == 1).Take(1200).ToHashSet();
    List<Guid> delivered = [.. emitted.Where(id => !missing.Contains(id))];
    _ = await h.DeliverInBatchesAsync(delivered, withStreamVersion: true);
    await EraFixtures.AgeDeduplicationPastRetentionAsync(h, delivered);
    return pair;
  }

  /// <summary>
  /// An origin whose history is longer than one audit re-verifies: 130 positions of entries across ten streams, epoch width
  /// and audit window 10, so an audit (at most <c>MaxAuditWindowsPerAudit</c> windows, 5 by default) re-verifies 50
  /// positions, as a deployed audit re-verifies 2,500,000 at the defaults. The consumer holds all of it.
  /// </summary>
  public static async Task<ConvergencePair> OriginWithHistoryLongerThanOneAuditAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("origin-rewriting-its-history", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    Guid[] streams = [.. Enumerable.Range(0, 10).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, 132, n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)),
      emitted);
    _ = await h.DeliverInBatchesAsync(emitted, withStreamVersion: true);
    return pair;
  }

  /// <summary>
  /// An origin's history of one entry type, epoch width 10: fillers, then a stream of five entries at B+1 to B+5, then
  /// fillers to B+12. Every event is delivered with its position and stream version except the stream's third entry.
  /// </summary>
  private static async Task<(ConvergencePair Pair, Guid Stream, List<Guid> Delivered, Guid Missing)> _streamWithAGapAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options,
      Action<Whizbang.Core.Messaging.StreamIntegrityOptions>? configure = null, bool objectArchives = false) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => {
      o.MaxAuditWindowSequences = (int)WIDTH;
      configure?.Invoke(o);
    }, objectArchives);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    var missing = Guid.Empty;
    for (var n = 1; n <= 5; n++) {
      var id = await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(stream, new EntryAppended(stream, n)), b + n);
      if (n == 3) {
        missing = id;
      } else {
        delivered.Add(id);
      }
    }
    await EraFixtures.FillToAsync(h, b + 12, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    return (pair, stream, delivered, missing);
  }
}
