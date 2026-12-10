// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A convergence scenario (#3010): a pair built, from synthetic data through real types, into a shape a deployed pair was
/// found in, and the verdict the harness reaches on it today.
/// </summary>
/// <param name="Name">The shape, never a service's name.</param>
/// <param name="Issues">The issues that describe the shape and the fix it waits for.</param>
/// <param name="Expected">The verdict on this branch. A scenario that is not <see cref="ConvergenceVerdict.Converges"/>
/// names the blocker its issue describes; the change that fixes it turns the expectation into
/// <see cref="ConvergenceVerdict.Converges"/>, so the harness proves the fix and fails until it is recorded.</param>
/// <param name="BuildAsync">Provisions the pair over the test's store.</param>
internal sealed record ConvergenceScenario(
    string Name, string Issues, ConvergenceVerdict Expected,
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

  /// <summary>
  /// What every stuck pair shows today: work that repeats without progress at the end of the run (a daily re-ask, a repair
  /// re-armed and given up again), the same ask on consecutive days, and the same ask more than once in one cycle.
  /// </summary>
  private const LivenessFinding LOOPS =
    LivenessFinding.RepeatsWithoutProgress | LivenessFinding.RepeatedAsk | LivenessFinding.DuplicateAskWithinACycle;

  /// <summary>Every scenario, by name.</summary>
  public static IReadOnlyList<ConvergenceScenario> All { get; } = [
    new("purged-before-positions-kept", "#2967, #2979",
      new ConvergenceVerdict(ConvergenceOutcome.Sealed, null, LOOPS, false),
      PurgedBeforePositionsKeptAsync),
    new("legacy-children-beside-an-excluded-duplicate", "#2962, #2991 (a)",
      ConvergenceVerdict.StopsAt(BlockerKind.LegacyChildUnplacedBesideExcludedDuplicate, LOOPS),
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: true)),
    new("legacy-children-placed-under-their-legacy-ids", "#2962, #2991 (b)",
      ConvergenceVerdict.StopsAt(BlockerKind.LegacyChildPlacedUnderItsLegacyId, LOOPS),
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: false)),
    new("stream-archived-before-its-history-arrived", "#2993",
      ConvergenceVerdict.StopsAt(BlockerKind.MissingFromArchivedStream, LOOPS),
      StreamArchivedBeforeItsHistoryArrivedAsync),
    new("seal-re-answer-older-than-the-deduplication-window", "#3007 (a)",
      new ConvergenceVerdict(ConvergenceOutcome.Sealed, null, LivenessFinding.IntegrityTrafficBecameHandlerWork, false),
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
      ConvergenceEmit.OlderBuildOf<StepRecorded>("1.65.0.0"));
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
  /// The consumer holds an origin's early history, minus one event it never received, and every deduplication row of that
  /// history is older than the retention window, so the engine purged it. The seal's re-answer for the early range redelivers
  /// the stream.
  /// </summary>
  public static async Task<ConvergencePair> SealReAnswerOlderThanTheDeduplicationWindowAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    // The deployed case was a re-answer thousands of events wide, past the bulk threshold, so the origin redelivered the
    // whole window of the type. The threshold is lowered to the scenario's one missing event to take the same path.
    var (pair, _, delivered, _) = await _streamWithAGapAsync("seal-re-answer-older-than-the-deduplication-window", connectionString,
      options, o => o.BulkBackfillThresholdEvents = 1);
    await EraFixtures.AgeDeduplicationPastRetentionAsync(pair.Harness, delivered);
    return pair;
  }

  /// <summary>
  /// An origin's history of one entry type, epoch width 10: fillers, then a stream of five entries at B+1 to B+5, then
  /// fillers to B+12. Every event is delivered with its position and stream version except the stream's third entry.
  /// </summary>
  private static async Task<(ConvergencePair Pair, Guid Stream, List<Guid> Delivered, Guid Missing)> _streamWithAGapAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options,
      Action<Whizbang.Core.Messaging.StreamIntegrityOptions>? configure = null) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => {
      o.MaxAuditWindowSequences = (int)WIDTH;
      configure?.Invoke(o);
    });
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
