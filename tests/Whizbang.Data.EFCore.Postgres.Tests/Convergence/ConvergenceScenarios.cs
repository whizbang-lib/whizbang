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
      "the seal passes an event nobody can position (#3014), and the position walk re-reads the placed event every lap",
      PurgedBeforePositionsKeptAsync),
    new("legacy-children-beside-an-excluded-duplicate", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap, and the stored stream digest still folds their legacy ids (#3035)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: true)),
    new("legacy-children-placed-under-their-legacy-ids", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap, and the stored stream digest still folds their legacy ids (#3035)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: false)),
    new("stream-archived-before-its-history-arrived", "#2993, #3016",
      "the repair is refused by the archived stream, given up, re-armed and given up again (#2993)",
      StreamArchivedBeforeItsHistoryArrivedAsync),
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
  /// #3047, the deployed lane split. A workflow step's composite emitted four children of two types. The consumer holds them
  /// under the ids it derived before #2266 (legacy ids, without the origin's position), each copy's first hop naming the
  /// origin, and the origin's own copies of the second and third reached it later through repair, so the stream holds both,
  /// interleaved. An earlier consumer release answered a repair with every event it held of the stream, all named as its
  /// own, so the origin holds the consumer's copies of the second and third children under the consumer's lane, and an
  /// earlier release's lane return (#2657, #2943) took those two copies for the consumer's own and moved them into its own
  /// lane. The consumer also writes history of its own, so its own lane seals epochs over the copies.
  /// </summary>
  /// <param name="connectionString">The consumer's store.</param>
  /// <param name="options">Its context options.</param>
  /// <returns>The pair, the copies the origin holds under the consumer's lane, and the composite's stream.</returns>
  public static async Task<(ConvergencePair Pair, Guid[] ShippedBack, Guid Stream)> OriginLaneSplitAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    var item = ConvergenceEmit.TypeOf<ItemStarted>();
    string[] types = [step, item, ConvergenceEmit.TypeOf<EntryAppended>()];
    const string name = "origin-events-returned-to-the-consumers-own-lane";
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    // The consumer numbers its own history one by one too, so the epochs its own lane seals sit where the scenario lays
    // them out, within one cycle's closures.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "ALTER SEQUENCE wh_commit_seq CACHE 1");
    Npgsql.NpgsqlConnection.ClearPool(new Npgsql.NpgsqlConnection(h.Consumer.ConnectionString));

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);

    var command = TrackedGuid.New().Value;
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    string[] childTypes = [step, item, step, item];
    TwoServiceEmit child(int k, Guid? id) => k % 2 == 0
      ? ConvergenceEmit.Of(stream, new StepRecorded(stream, k), id)
      : ConvergenceEmit.Of(stream, new ItemStarted(stream, k), id);
    var copies = await h.EmitAsync([.. Enumerable.Range(0, 4).Select(k =>
      child(k, Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, k, childTypes[k])))]);
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);

    await EraFixtures.ChildrenWrittenBeforeTheLegacyBoundaryAsync(h, command, copies);
    var held = new Guid[copies.Length];
    for (var k = 0; k < copies.Length; k++) {
      var rendering = k % 2 == 0 ? ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65) : ConvergenceEmit.OlderBuildOf<ItemStarted>(1, 65);
      held[k] = EraFixtures.LegacyChildId(composite, k, rendering);
      _ = await h.DeliverUnderAsync(copies[k], held[k], withSequence: false);
    }
    _ = await h.DeliverAsync([copies[1], copies[2]], withStreamVersion: true);
    Guid[] shippedBack = [held[1], held[2]];
    await EraFixtures.ShipCopiesBackToTheOriginAsync(h, composite, [(held[1], child(1, null)), (held[2], child(2, null))]);
    await EraFixtures.ReturnToTheConsumersOwnLaneAsAnEarlierReleaseDidAsync(h, shippedBack);

    var notes = TrackedGuid.New().Value;
    var copiesAt = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", held));
    await EraFixtures.FillConsumerToAsync(h, ((copiesAt / WIDTH) + 2) * WIDTH,
      n => ConvergenceEmit.Of(notes, new ConvergenceConsumer.NoteTaken(notes, n)));
    return (pair, shippedBack, stream);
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
