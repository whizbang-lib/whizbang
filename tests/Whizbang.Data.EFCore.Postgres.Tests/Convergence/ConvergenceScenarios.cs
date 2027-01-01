// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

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

  /// <summary>The engine's default <c>dedup_retention_days</c>.</summary>
  private const int DEDUPLICATION_RETENTION_DAYS = 30;

  /// <summary>EventFlags.Ephemeral, as an ephemeral event is stored and carried.</summary>
  private const int EPHEMERAL = 8;

  /// <summary>Every scenario, by name.</summary>
  public static IReadOnlyList<ConvergenceScenario> All { get; } = [
    new("purged-before-positions-kept", "#2967, #2979, #3014, #3015, #3016",
      "the held event is escalated to an operator in more than one cycle before it is placed (#3015); since #3014 the seal "
      + "no longer passes it unplaced",
      PurgedBeforePositionsKeptAsync),
    new(STREAMS_PLACED_BY_VERIFICATION_DUE_FOR_ARCHIVING, "#3416",
      "the cut of each stream is refused in every cycle it is tried: it waits for the origin position of an event that was "
      + "placed by verification, which the position walk never asks for again, so the run never reaches a fixed point",
      StreamsPlacedByVerificationDueForArchivingAsync),
    new("purged-whole-stream-held-unpositioned", "#3071",
      "the consumer holds a stream the origin purged whole before it kept positions, every event without its position, beside "
      + "another such event of the bucket in a later epoch; verified placement needs positioned neighbours and the window "
      + "proof needs every held event of the bucket, so no epoch is ever proven and the seal stops at the first",
      (cs, o) => PurgedWholeStreamHeldUnpositionedAsync(cs, o, acrossTwoEpochs: false)),
    new("purged-whole-stream-held-unpositioned-across-two-epochs", "#3071",
      "as purged-whole-stream-held-unpositioned, the stream's events spread across two epochs",
      (cs, o) => PurgedWholeStreamHeldUnpositionedAsync(cs, o, acrossTwoEpochs: true)),
    new("held-stream-starts-whose-epochs-differ", "#3075",
      "the held starts of three streams belong to two epochs: the window proof places a bucket all or none in one epoch, so "
      + "neither epoch is ever proven and the seal stops at the first start",
      HeldStreamStartsWhoseEpochsDifferAsync),
    new("legacy-children-beside-an-excluded-duplicate", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap (#3015, #3016)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: true)),
    new("legacy-children-placed-under-their-legacy-ids", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap (#3015, #3016)",
      (cs, o) => LegacyChildrenAsync(cs, o, withExcludedDuplicate: false)),
    new("legacy-children-placed-before-their-origin-ids-were-kept", "#2991, #3067",
      "the placed-child re-ask probes the store per held child for a sibling under its composite prefix; on a store far "
      + "larger than the origin's lane that probe reads the whole lane per child and times out (the pair is too small to "
      + "show it; the plan-shape test of the re-ask does)",
      (cs, o) => LegacyChildrenPlacedBeforeTheirOriginIdsWereKeptAsync(cs, o, oneChildType: false)),
    new("legacy-children-placed-before-their-origin-ids-were-kept-one-child-type-per-composite", "#2991, #3067",
      "the consumer holds one child per composite prefix, so the re-ask's sibling probe never selects it: the stream stays "
      + "recorded as an identity difference and the seal stops at the first child (LegacyChildPlacedUnderItsLegacyId)",
      (cs, o) => LegacyChildrenPlacedBeforeTheirOriginIdsWereKeptAsync(cs, o, oneChildType: true)),
    new("legacy-children-placed-then-archived", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap (#3015, #3016)",
      LegacyChildrenPlacedThenArchivedAsync),
    new("legacy-child-excluded-after-placement", "#2962, #2991, #3015, #3016, #3035",
      "the position walk re-reads the placed children every lap (#3015, #3016)",
      LegacyChildExcludedAfterPlacementAsync),
    new("legacy-children-sent-back-to-their-origin", "#3246",
      "the origin's inbox dispatch stores the children of the consumer's bundle, which are its own events under the ids the "
      + "consumer derived, as received from the consumer: a second copy of its history in the consumer's lane there "
      + "(OwnEventHeldAsReceived)",
      LegacyChildrenSentBackToTheirOriginAsync),
    new("legacy-children-beside-a-duplicate-not-yet-excluded", "#2818, #3184",
      "the consumer holds the origin's copy of a legacy child beside the child, and nothing excludes the child until the "
      + "origin has answered it unknown three times, asked once a day",
      LegacyChildrenBesideADuplicateNotYetExcludedAsync),
    new("legacy-child-duplicate-with-a-different-body-beside-unplaced-siblings", "#3242",
      "the consumer's legacy copy of a child differs from the origin's copy beside it in the fields the origin stamped at "
      + "store time, so no rule recognizes it as a duplicate: the origin answers it unknown to the bound and it is escalated, "
      + "and while it is held the origin cannot place its two siblings by correspondence, so the epoch they sit in never "
      + "matches and the seal stays inside it",
      (cs, o) => LegacyChildDuplicateWithADifferentBodyAsync(cs, o, withSiblings: true)),
    new("legacy-child-duplicate-with-a-different-body-alone", "#3242",
      "the consumer consumes only the duplicated child's type, and its legacy copy differs from the origin's copy beside it "
      + "in the fields the origin stamped at store time, so no rule recognizes it as a duplicate: it is escalated to an "
      + "operator and the seal stops before it",
      (cs, o) => LegacyChildDuplicateWithADifferentBodyAsync(cs, o, withSiblings: false)),
    new("legacy-children-placed-above-the-seal-beside-a-mismatch", "#3200",
      "a type-level mismatch in the same tenant and type drills down to stream level over the window, whose chunk fold "
      + "omits placed-child corrections, marks the already-placed children unhealable, re-arms them, and marks them again",
      LegacyChildrenPlacedAboveTheSealBesideAMismatchAsync),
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
    new("published-without-a-sequence-received-before-its-position", "#3045, #3016, #3029",
      "once every held event is positioned, the position walk still rewrites its row every lap with nothing to ask "
      + "(#3016, #3029: a walk with nothing to ask parks). Before #3045 the fill never asked an ephemeral event's position, "
      + "so the seal passed four events held without one",
      PublishedWithoutASequenceAsync),
    new("eligibility-matrix", "#3045, #3016, #3029",
      "the position walk rewrites its row every lap over the excluded events it never asks (#3016, #3029: a walk with "
      + "nothing to ask parks). Before #3045 the seal passed the ephemeral events held without a position",
      EligibilityMatrixAsync),
    new("deduplication-remembers-an-event-the-store-never-held", "#3044",
      "the engine's purge of a stuck inbox row keeps the deduplication row of an event it never stored",
      (cs, o) => DeduplicationWithoutTheStoredEventAsync(cs, o, deduplicationDaysOld: null)),
    new("a-lost-event-repaired-just-inside-the-deduplication-window", "#3044",
      "a repair of an event deduplication remembers and the store never held is dropped as a duplicate",
      (cs, o) => DeduplicationWithoutTheStoredEventAsync(cs, o, deduplicationDaysOld: DEDUPLICATION_RETENTION_DAYS - 1)),
    new("a-lost-event-repaired-just-past-the-deduplication-window", "#3044",
      "a repair of an event whose deduplication row has just been purged is a first observation again",
      (cs, o) => DeduplicationWithoutTheStoredEventAsync(cs, o, deduplicationDaysOld: DEDUPLICATION_RETENTION_DAYS + 1)),
    new("the-consumers-copy-removed-later-then-repaired", "#3044",
      "a stream that lost its first event, its deduplication row kept, reads as truncated, so its repair is refused",
      ConsumersCopyRemovedLaterAsync),
    new("a-lost-first-event-the-upgrade-left-unknown-is-settled-by-its-origin", "#3044",
      "the upgrade cannot classify a stream's start, and nothing asks the origin whether it still holds the lost first event",
      (cs, o) => StreamStartAsync(cs, o, StreamStartShape.LostTheOriginHoldsIt)),
    new("a-cut-that-recorded-no-floor-is-told-by-its-archive", "#3044",
      "the upgrade cannot classify a stream's start from the archive its cut left",
      (cs, o) => StreamStartAsync(cs, o, StreamStartShape.CutWithItsArchive)),
    new("a-cut-that-recorded-no-floor-the-origin-made-too", "#3044",
      "the upgrade cannot classify a stream's start, and nothing asks the origin, which cut the same prefix",
      (cs, o) => StreamStartAsync(cs, o, StreamStartShape.CutTheOriginCutToo)),
    new("a-cut-neither-side-recorded-is-reported-for-an-operator", "#3044",
      "the upgrade cannot classify a stream's start, and nothing asks the origin, which lost the same prefix",
      (cs, o) => StreamStartAsync(cs, o, StreamStartShape.NeitherSideRecordedIt)),
    new("an-origin-that-predates-the-question-leaves-the-start-unknown", "#3044",
      "the upgrade cannot classify a stream's start",
      (cs, o) => StreamStartAsync(cs, o, StreamStartShape.TheOriginPredatesTheQuestion)),
    new("archived-history-redelivered-past-the-deduplication-window", "#3044",
      "a window's redelivery brings events the consumer archived, their deduplication rows past retention, and the "
      + "inbox takes them as new work instead of as events it holds",
      ArchivedHistoryRedeliveredPastTheDeduplicationWindowAsync),
    new("superseding-history-sealed-before-its-declaration", "#3236",
      "the superseding reconcile stamps a key on history both sides had already sealed, and the store recorded no touch of an "
      + "update of the key, so the origin's sealed epoch kept counting the history as plain events. An entry of that epoch "
      + "reaching the consumer late refolds the consumer's copy from its rows; the origin answers the epoch from its stored fold, "
      + "so the type fold mismatches while every stream matches: the drill-down names no stream and the seal stops below the epoch",
      SupersedingHistorySealedBeforeItsDeclarationAsync),
    new("consumer-restored-from-an-earlier-backup", "#3044",
      "everything the origin wrote after the backup's point must be re-sent and accepted",
      ConsumerRestoredFromAnEarlierBackupAsync),
    new(SEALED_EPOCH_RICHER_THAN_ONE_CHUNK, "#3293",
      "the seal stops for good at the start of the sealed epoch that holds more owned (tenant, type) buckets than one "
      + "manifest chunk carries: the origin shortens the window no further than the epoch, its answer goes out in several "
      + "chunks, and the consumer certifies only a one-chunk answer (EpochAnswerOverOneChunk)",
      SealedEpochRicherThanOneChunkAsync),
  ];

  /// <summary>The #3293 scenario's name.</summary>
  public const string SEALED_EPOCH_RICHER_THAN_ONE_CHUNK = "sealed-epoch-richer-than-one-chunk";

  /// <summary>The digests one manifest chunk carries in the #3293 scenario: fewer than its epoch's buckets.</summary>
  public const int CHUNK_DIGESTS = 3;

  /// <summary>
  /// #3293: an origin's history of one entry type, epoch width 10, the manifest chunk lowered to
  /// <see cref="CHUNK_DIGESTS"/> digests: fillers of one tenant, then eight entries of eight tenants at B+1 to B+8 (eight
  /// owned buckets in the sealed epoch [B, B+10)), then fillers past the next epoch. Everything is delivered with its position
  /// and stream version, so the two sides agree and only the epoch's answer in several chunks can stop the seal.
  /// </summary>
  public static async Task<ConvergencePair> SealedEpochRicherThanOneChunkAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(SEALED_EPOCH_RICHER_THAN_ONE_CHUNK, connectionString, options, types, o => {
      o.MaxAuditWindowSequences = (int)WIDTH;
      o.MaxDigestsPerManifest = CHUNK_DIGESTS;
    });
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    for (var n = 1; n <= 8; n++) {
      var stream = TrackedGuid.New().Value;
      delivered.Add(await EraFixtures.EmitAtAsync(h,
        ConvergenceEmit.Of(stream, new EntryAppended(stream, n)) with { Tenant = $"tenant-{n}" }, b + n));
    }
    await EraFixtures.FillToAsync(h, b + (2 * WIDTH) + 2, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    return pair;
  }

  /// <summary>
  /// An origin purged short-lived item streams by their disposition before it kept per-event positions (before migration
  /// 1175). The consumer had received some of their events without the origin's position. One such event lies between
  /// positioned neighbours inside one epoch, so verification can place it; another's neighbours span two epochs, as an item
  /// stream that lived across an epoch boundary does, and no placement can be verified for it.
  /// </summary>
  public static async Task<ConvergencePair> PurgedBeforePositionsKeptAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) =>
    (await _purgedBeforePositionsKeptAsync("purged-before-positions-kept", connectionString, options)).Pair;

  /// <summary>The #3416 scenario's name.</summary>
  public const string STREAMS_PLACED_BY_VERIFICATION_DUE_FOR_ARCHIVING = "streams-placed-by-verification-due-for-archiving";

  /// <summary>
  /// #3416: <see cref="PurgedBeforePositionsKeptAsync"/>'s pair, whose consumer ended both item streams: each is sealed and its
  /// disposition due, under the cut gate a sealing host runs with. Each holds one event without the origin's position, which
  /// only verification can place, so neither can be archived before it is placed, and both must be once it is.
  /// </summary>
  public static async Task<ConvergencePair> StreamsPlacedByVerificationDueForArchivingAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, streams) = await _purgedBeforePositionsKeptAsync(STREAMS_PLACED_BY_VERIFICATION_DUE_FOR_ARCHIVING, connectionString, options);
    await EraFixtures.EndOnConsumerAsync(pair.Harness, streams, pair.Clock.GetUtcNow());
    return pair;
  }

  private static async Task<(ConvergencePair Pair, Guid[] Streams)> _purgedBeforePositionsKeptAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<ItemStarted>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types,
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
    return (pair, [inEpoch, spanning]);
  }

  /// <summary>
  /// #3071: the origin purged a stream whole by its disposition before it kept per-event positions, and the consumer had
  /// received every event of it without the origin's position, so no event has a positioned neighbour. Another event of the
  /// same bucket, of another purged stream, is held the same way in a later epoch. With <paramref name="acrossTwoEpochs"/>
  /// the stream's own events span two epochs.
  /// </summary>
  public static async Task<ConvergencePair> PurgedWholeStreamHeldUnpositionedAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool acrossTwoEpochs) {
    var name = acrossTwoEpochs ? "purged-whole-stream-held-unpositioned-across-two-epochs" : "purged-whole-stream-held-unpositioned";
    long[] streamAt = acrossTwoEpochs ? [8, 9, 12] : [2, 3, 4];
    return await _heldWithoutPositionsThenPurgedAsync(name, connectionString, options,
      [.. streamAt.Select((at, k) => (Stream: 0, Version: k + 1, At: at, Held: true)), (Stream: 1, Version: 1, At: 15L, Held: true)]);
  }

  /// <summary>
  /// #3075: three streams' starts are held without the origin's position, each beside its positioned next event, and the
  /// origin purged them before it kept positions, so it cannot place the starts. Two starts lie in one epoch, the third in
  /// the next: one bucket's held events whose true epochs differ.
  /// </summary>
  public static Task<ConvergencePair> HeldStreamStartsWhoseEpochsDifferAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) =>
    _heldWithoutPositionsThenPurgedAsync("held-stream-starts-whose-epochs-differ", connectionString, options, [
      (Stream: 0, Version: 1, At: 1L, Held: true), (Stream: 0, Version: 2, At: 2L, Held: false),
      (Stream: 1, Version: 1, At: 3L, Held: true), (Stream: 1, Version: 2, At: 4L, Held: false),
      (Stream: 2, Version: 1, At: 12L, Held: true), (Stream: 2, Version: 2, At: 13L, Held: false),
    ]);

  // Streams of ItemCompleted events written at the given offsets past an epoch boundary, among fillers; the consumer holds
  // the marked ones without the origin's position and the rest with it, and the origin then purges those streams before it
  // kept per-event positions.
  private static async Task<ConvergencePair> _heldWithoutPositionsThenPurgedAsync(string name, string connectionString,
      DbContextOptions<WorkCoordinationDbContext> options, IReadOnlyList<(int Stream, int Version, long At, bool Held)> events) {
    string[] types = [ConvergenceEmit.TypeOf<ItemStarted>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var streams = Enumerable.Range(0, events.Max(e => e.Stream) + 1).Select(_ => TrackedGuid.New().Value).ToArray();
    var delivered = new List<Guid>();
    var withoutPosition = new List<Guid>();
    TwoServiceEmit filler(int step) => ConvergenceEmit.Of(fillers, new ItemStarted(fillers, step));

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    foreach (var e in events.OrderBy(e => e.At)) {
      await EraFixtures.FillToAsync(h, b + e.At - 1, filler, delivered);
      var id = await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(streams[e.Stream], new ItemCompleted(streams[e.Stream], e.Version)), b + e.At);
      (e.Held ? withoutPosition : delivered).Add(id);
    }
    await EraFixtures.FillToAsync(h, b + 32, filler, delivered);

    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    _ = await h.DeliverAsync(withoutPosition, withSequence: false, withStreamVersion: true);
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, streams);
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
    var name = withExcludedDuplicate ? "legacy-children-beside-an-excluded-duplicate" : "legacy-children-placed-under-their-legacy-ids";
    var (pair, _, copies, held) = await _legacyChildrenAsync(name, connectionString, options);
    if (withExcludedDuplicate) {
      var h = pair.Harness;
      _ = await h.DeliverAsync([copies[1]], withStreamVersion: true);
      await EraFixtures.ExcludeAsDuplicateByRuleAsync(h, [held[1]]);
    }
    return pair;
  }

  /// <summary>
  /// #3246: the legacy children of <see cref="LegacyChildrenAsync"/>, which the consumer holds under the ids it derived, are
  /// sent back to the origin: a consumer on a release before #2032 answered a repair with every event it held of the stream,
  /// all named as its own (<see cref="TwoServiceHarness.SendBackToTheOriginAsync"/>). The origin receives the bundle on this
  /// release, through its own inbox dispatch, so it must refuse every child (they are of its own types) and end holding none
  /// of its own events as received from the consumer, while the consumer's side converges as the legacy children's does.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenSentBackToTheirOriginAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, _, _, held) = await _legacyChildrenAsync("legacy-children-sent-back-to-their-origin", connectionString, options);
    pair.OwnHistoryStaysOwn = true;
    _ = await pair.Harness.SendBackToTheOriginAsync(held);
    return pair;
  }

  /// <summary>
  /// #3184: the legacy children of <see cref="LegacyChildrenAsync"/>, with the origin's copy of the middle child delivered
  /// beside the consumer's legacy copy of it, as a repair delivers it, and that copy not excluded yet: the shape the #2818
  /// rule excludes once the origin has answered it unknown three times, and the operator's cleanup excludes at once. The
  /// consumer derived the children before its own legacy-child boundary, as a deployed consumer did before it upgraded.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenBesideADuplicateNotYetExcludedAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, _, copies, _) = await _legacyChildrenAsync("legacy-children-beside-a-duplicate-not-yet-excluded", connectionString, options);
    var h = pair.Harness;
    _ = await h.DeliverAsync([copies[1]], withStreamVersion: true);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    return pair;
  }

  /// <summary>
  /// #3242: a workflow step's composite emitted three children of three types, the middle one carrying fields the origin
  /// stamps at store time (<see cref="StepStamped"/>). The consumer derived its own ids for them before #2266 and holds them
  /// without the origin's position; it stored the middle one with the body it rendered from the composite as published: no
  /// account, an empty originating service, and its own send time a few milliseconds off. The origin's copy of the middle
  /// child later reached it through repair, beside its legacy copy. With <paramref name="withSiblings"/> false the consumer
  /// consumes only the middle child's type and holds only it. #3281: <paramref name="twinnedComposites"/> such composites,
  /// each in a stream of its own.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildDuplicateWithADifferentBodyAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool withSiblings, int twinnedComposites = 1) {
    string[] children = [ConvergenceEmit.TypeOf<StepRecorded>(), ConvergenceEmit.TypeOf<StepStamped>(), ConvergenceEmit.TypeOf<ItemCompleted>()];
    var entry = ConvergenceEmit.TypeOf<EntryAppended>();
    string[] types = withSiblings ? [.. children, entry] : [children[1], entry];
    var name = withSiblings
      ? "legacy-child-duplicate-with-a-different-body-beside-unplaced-siblings"
      : "legacy-child-duplicate-with-a-different-body-alone";
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);

    List<(Guid Command, Guid Composite, IReadOnlyList<Guid> Copies, StepStamped Stamped)> emitted = [];
    for (var k = 0; k < twinnedComposites; k++) {
      var composite = TrackedGuid.New().Value;
      var stream = TrackedGuid.New().Value;
      var stamped = new StepStamped(stream, 1, TrackedGuid.New().Value, "origin-service", ConvergencePair.Start.AddMinutes(-5));
      var copies = await h.EmitAsync(
        ConvergenceEmit.Of(stream, new StepRecorded(stream, 0), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 0, children[0])),
        ConvergenceEmit.Of(stream, stamped, Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 1, children[1])),
        ConvergenceEmit.Of(stream, new ItemCompleted(stream, 2), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 2, children[2])));
      emitted.Add((TrackedGuid.New().Value, composite, copies, stamped));
    }
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);

    foreach (var (command, composite, copies, stamped) in emitted) {
      // The receiver's rendering: the three fields the origin stamps at store time differ, every other field is equal.
      var receiverBody = ConvergenceEmit.ReceiverRenderingOf(
        stamped with { AccountId = null, OriginatingService = "", SentAt = stamped.SentAt.AddTicks(47_000) });
      List<(int, string, string?)> held = [(1, ConvergenceEmit.OlderBuildOf<StepStamped>(1, 65), receiverBody)];
      if (withSiblings) {
        held.Insert(0, (0, ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65), null));
        held.Add((2, ConvergenceEmit.OlderBuildOf<ItemCompleted>(1, 65), null));
      }
      _ = await EraFixtures.HoldChildrenUnderLegacyIdsWithReceiverBodiesAsync(h, command, composite, [.. copies], held);
      _ = await h.DeliverAsync([copies[1]], withStreamVersion: true);
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    return pair;
  }

  /// <summary>
  /// #3200: placed composite children (<c>wh_placed_child_origin_ids</c>) sit in the same window and (tenant, type) as an
  /// unexcluded duplicate (#3184). The type-level fold sees the duplicate's mismatch and drills down to stream level over
  /// the window; if the chunk fold omits placed-child corrections, the already-placed children's streams are marked
  /// unhealable, re-armed, and marked again even after the duplicate is excluded.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenPlacedAboveTheSealBesideAMismatchAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    string[] types = [step, ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("legacy-children-placed-above-the-seal-beside-a-mismatch",
      connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);

    // Composite 1: already placed under legacy ids with origin ids recorded in wh_placed_child_origin_ids, above the seal.
    var command1 = TrackedGuid.New().Value;
    var composite1 = TrackedGuid.New().Value;
    var stream1 = TrackedGuid.New().Value;
    var copies1 = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k =>
      ConvergenceEmit.Of(stream1, new StepRecorded(stream1, k), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite1, k, step)))]);

    // Composite 2 in the SAME window [b, b + WIDTH) and SAME type (StepRecorded): holds an unexcluded duplicate beside the origin's copy.
    var composite2 = TrackedGuid.New().Value;
    var stream2 = TrackedGuid.New().Value;
    var copies2 = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(k =>
      ConvergenceEmit.Of(stream2, new StepRecorded(stream2, k), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite2, k, step)))]);

    // Advance origin head cleanly past the next sealed epoch.
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);

    var placedHeld = await EraFixtures.HoldChildrenUnderLegacyIdsAsync(h, command1, composite1, copies1,
      ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65));
    await EraFixtures.PlaceLegacyChildrenAsync(h, placedHeld);

    _ = await h.DeliverAsync([.. copies2], withStreamVersion: true);
    var dupId = EraFixtures.LegacyChildId(composite2, 1, ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65));
    _ = await h.DeliverUnderAsync(copies2[1], dupId, withSequence: false);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    return pair;
  }

  /// <summary>
  /// #3067, round 11: composites of three children (a <see cref="StepRecorded"/>, then two <see cref="ItemStarted"/>) that
  /// the consumer holds under the ids it derived before #2266, placed at the origin's positions by a fill before migration
  /// 1192 kept origin ids, so no origin id is recorded and every window holding one folds differently from the origin's at
  /// the same count. With <paramref name="oneChildType"/> the consumer consumes only the first child's type, so it holds
  /// one child under each composite's prefix, with no sibling. The audit records each stream as an identity difference
  /// once it sees it the same way twice (1304); the position fill then asks the origin for the children's ids (1305, 1308),
  /// and the pair must seal.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenPlacedBeforeTheirOriginIdsWereKeptAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, bool oneChildType) {
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    var item = ConvergenceEmit.TypeOf<ItemStarted>();
    var entry = ConvergenceEmit.TypeOf<EntryAppended>();
    string[] types = oneChildType ? [step, entry] : [step, item, entry];
    var name = oneChildType
      ? "legacy-children-placed-before-their-origin-ids-were-kept-one-child-type-per-composite"
      : "legacy-children-placed-before-their-origin-ids-were-kept";
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);

    var stream = TrackedGuid.New().Value;
    var composites = new List<(Guid Composite, List<Guid> Copies)>();
    for (var c = 0; c < 2; c++) {
      var composite = TrackedGuid.New().Value;
      var copies = await h.EmitAsync(
        ConvergenceEmit.Of(stream, new StepRecorded(stream, c), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 0, step)),
        ConvergenceEmit.Of(stream, new ItemStarted(stream, (c * 2) + 1), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 1, item)),
        ConvergenceEmit.Of(stream, new ItemStarted(stream, (c * 2) + 2), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 2, item)));
      composites.Add((composite, [.. copies]));
    }
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);

    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    (int, string)[] held = oneChildType
      ? [(0, ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65))]
      : [(0, ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 65)), (1, ConvergenceEmit.OlderBuildOf<ItemStarted>(1, 65)),
         (2, ConvergenceEmit.OlderBuildOf<ItemStarted>(1, 65))];
    foreach (var (composite, copies) in composites) {
      _ = await EraFixtures.HoldChildrenPlacedBeforeTheirOriginIdsWereKeptAsync(h, TrackedGuid.New().Value, composite, copies, held);
    }
    return pair;
  }

  /// <summary>
  /// #3035: the legacy children of <see cref="LegacyChildrenAsync"/> are placed at their origin's copies with the origin's
  /// ids recorded, and the consumer then archives their stream. The cut carries the children's digest under the legacy ids
  /// they are held under, and the consumer's epochs close after it.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildrenPlacedThenArchivedAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, stream, _, held) = await _legacyChildrenAsync("legacy-children-placed-then-archived", connectionString, options);
    await EraFixtures.PlaceLegacyChildrenAsync(pair.Harness, held);
    await EraFixtures.ArchiveOnConsumerAsync(pair.Harness, stream);
    return pair;
  }

  /// <summary>
  /// #3035: the legacy children of <see cref="LegacyChildrenAsync"/> are placed at their origin's copies with the origin's
  /// ids recorded, and an operator then excludes the middle one from integrity. The origin still counts its copy, under its
  /// own id.
  /// </summary>
  public static async Task<ConvergencePair> LegacyChildExcludedAfterPlacementAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, _, _, held) = await _legacyChildrenAsync("legacy-child-excluded-after-placement", connectionString, options);
    await EraFixtures.PlaceLegacyChildrenAsync(pair.Harness, held);
    await EraFixtures.ExcludeByOperatorAsync(pair.Harness, [held[1]]);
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
  /// #3236: events of a type later declared superseding (era "superseding history before its declaration", #2110), each in
  /// its own stream so no key has an older copy to supersede, stored by the origin and delivered, then filled past by two
  /// epochs. Both sides seal that epoch, as the earlier release did, and then the release that declares the type superseding
  /// stamps each event's key (the superseding reconcile): the key changes what the epoch folds (a keyed event is counted as
  /// its slot), so both sides' sealed epochs must be refolded. Both sides stamp the same keys, so two stale folds would still
  /// agree; but one entry of that epoch reaches the consumer late, after the stamp, and the store refolds the consumer's
  /// epoch from its rows at that commit. An origin whose sealed fold still counts the history as plain events answers that
  /// epoch from the stored fold, so the two never agree again.
  /// </summary>
  public static async Task<ConvergencePair> SupersedingHistorySealedBeforeItsDeclarationAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<ItemSettingChanged>(), ConvergenceEmit.TypeOf<EntryAppended>()];
    // An audit window three epochs wide, as a deployed window is many epochs wide: the epochs it covers whole are answered from
    // their stored folds. A window one epoch wide starts one past the seal and never covers an epoch whole.
    var pair = await ConvergencePair.CreateAsync("superseding-history-sealed-before-its-declaration", connectionString, options,
      types, o => o.MaxAuditWindowSequences = (int)(3 * WIDTH));
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var delivered = new List<Guid>();
    var fillers = TrackedGuid.New().Value;
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    // The history sits in epoch 1, which the first audit window covers whole, so the origin answers it from its stored fold;
    // positions start at 1, so no window covers epoch 0 whole.
    await EraFixtures.FillToAsync(h, WIDTH + 1, filler, delivered);
    // Stored as before the declaration: the emit writes no superseding flag and no key.
    Guid[] streams = [.. Enumerable.Range(0, 3).Select(_ => TrackedGuid.New().Value)];
    delivered.AddRange(await h.EmitAsync([.. streams.Select(s => ConvergenceEmit.Of(s,
      new ItemSettingChanged { ItemId = s, Name = "color", Value = "blue" }))]));
    // One entry of the history's epoch reaches the consumer late, after the upgrade below.
    var late = (await h.EmitAsync(filler(-1)))[0];
    await EraFixtures.FillToAsync(h, ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    // The earlier release sealed this history on both sides; the release that declares the type superseding then stamps it,
    // through the reconcile's own entry point.
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      _ = await h.CloseDigestEpochsAsync(store);
      await h.RunMaintenanceStepAsync(store, SupersedingHistoryReconcileStep.FromServices, pass: 0);
    }
    // The late entry lands in the consumer's sealed epoch, which the store refolds from the consumer's rows at its commit.
    _ = await h.DeliverAsync([late], withStreamVersion: true);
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
  /// #3045: an origin publishes events before it stamps their positions, so they reach the consumer without one: ephemeral
  /// presence pings (declared ephemeral on both sides, each on a stream of its own, as an ephemeral stream holds nothing
  /// else) and durable entries alike. Each lands inside a window the origin's checkpoint counts; the consumer holds every
  /// one of them, under the origin's id, without its position.
  /// </summary>
  public static async Task<ConvergencePair> PublishedWithoutASequenceAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<PresenceNoted>()];
    var pair = await ConvergencePair.CreateAsync("published-without-a-sequence-received-before-its-position", connectionString,
      options, types, o => o.MaxAuditWindowSequences = (int)WIDTH, declaredEphemeral: [typeof(PresenceNoted)]);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);

    var fillers = TrackedGuid.New().Value;
    var entries = TrackedGuid.New().Value;
    Guid[] presence = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    var delivered = new List<Guid>();
    var beforeTheirPositions = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    TwoServiceEmit ping(Guid stream, int n) => ConvergenceEmit.Of(stream, new PresenceNoted(stream, n)) with { Flags = EPHEMERAL };

    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ping(presence[0], 1), b + 1));
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ping(presence[1], 1), b + 2));
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ping(presence[0], 2), b + 3));
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(entries, new EntryAppended(entries, 1)), b + 4));
    await EraFixtures.FillToAsync(h, b + 12, filler, delivered);
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ping(presence[1], 2), b + 13));
    beforeTheirPositions.Add(await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(entries, new EntryAppended(entries, 2)), b + 14));
    await EraFixtures.FillToAsync(h, b + 22, filler, delivered);

    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, beforeTheirPositions);
    return pair;
  }

  /// <summary>
  /// #3045: the eligibility matrix. Every eligibility class the harness can write (a durable event, the control; an
  /// ephemeral event; an event the consumer excluded from integrity; a superseding key's older copy beside its newer one;
  /// an event of a type the consumer does not consume; an event the consumer wrote itself on a stream of its own) in every
  /// state it can be in (held at the origin's position; held without it; on a stream the consumer archived; on a stream
  /// the origin purged, its positions kept), each on a stream of its own, interleaved over several epochs of the origin.
  /// Every count (the origin's checkpoint, the consumer's recount, the windowed folds, the stored digests, the sealed
  /// epochs, the census) must agree, and no window may be reported short.
  /// </summary>
  public static async Task<ConvergencePair> EligibilityMatrixAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<PresenceNoted>()];
    var pair = await ConvergencePair.CreateAsync("eligibility-matrix", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH, declaredEphemeral: [typeof(PresenceNoted)]);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var positioned = new List<Guid>();
    var unpositioned = new List<Guid>();
    var excluded = new List<Guid>();
    var archivedStreams = new List<Guid>();
    var purgedStreams = new List<Guid>();
    TwoServiceEmit entry(Guid stream, int n) => ConvergenceEmit.Of(stream, new EntryAppended(stream, n));
    TwoServiceEmit ping(Guid stream, int n) => ConvergenceEmit.Of(stream, new PresenceNoted(stream, n)) with { Flags = EPHEMERAL };
    TwoServiceEmit keyed(Guid stream, int n) => entry(stream, n) with { Flags = TwoServiceHarness.FLAG_SUPERSEDING, Key = "slot" };

    async Task cellAsync(Func<Guid, int, TwoServiceEmit> make, string state, bool exclude = false) {
      var stream = TrackedGuid.New().Value;
      for (var n = 1; n <= 2; n++) {
        var id = (await h.EmitAsync(make(stream, n)))[0];
        (state == "unpositioned" ? unpositioned : positioned).Add(id);
        if (exclude && n == 2) {
          excluded.Add(id);
        }
      }
      if (state == "archived") {
        archivedStreams.Add(stream);
      } else if (state == "purged") {
        purgedStreams.Add(stream);
      }
    }

    foreach (var state in new[] { "positioned", "unpositioned", "archived", "purged" }) {
      await cellAsync(entry, state);
      await cellAsync(ping, state);
      await cellAsync(keyed, state);
      await cellAsync(entry, state, exclude: true);
      // A type the consumer does not consume: the origin counts it, and no comparison of this pair reads it.
      _ = await h.EmitAsync(ConvergenceEmit.Of(TrackedGuid.New().Value, new ItemStarted(TrackedGuid.New().Value, 1)));
    }
    var fillers = TrackedGuid.New().Value;
    var head = await EraFixtures.OriginHeadAsync(h);
    await EraFixtures.FillToAsync(h, (((head / WIDTH) + 2) * WIDTH) + 2, n => entry(fillers, n), positioned);

    _ = await h.DeliverAsync(positioned, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, unpositioned);
    // The consumer's own events, on a stream of its own: a lane no comparison with the origin reads.
    var own = TrackedGuid.New().Value;
    _ = await h.EmitOnConsumerAsync(entry(own, 1), entry(own, 2));
    await EraFixtures.ExcludeByOperatorAsync(h, excluded);
    foreach (var stream in archivedStreams) {
      await EraFixtures.ArchiveOnConsumerAsync(h, stream);
    }
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'stream-disposition', @r)",
      ("s", purgedStreams.ToArray()), ("p", TrackedGuid.New().Value), ("r", EraFixtures.DISPOSITION_PURGE_REASON));
    return pair;
  }

  /// <summary>
  /// #3044: an origin's stream of one event reaches the consumer's inbox, its deduplication row commits with the inbox
  /// row, and the event is never stored. Without <paramref name="deduplicationDaysOld"/>, the row waits unclaimed past
  /// <c>stuck_inbox_retention_days</c> and the engine's maintenance purges it, as a deployed consumer's did: the consumer
  /// then holds nothing of the event or its stream but what deduplication remembers. With it, the inbox row is lost from
  /// outside the engine and the deduplication row is that many days old when the engine first meets the pair, inside or
  /// past <c>dedup_retention_days</c>.
  /// </summary>
  public static async Task<ConvergencePair> DeduplicationWithoutTheStoredEventAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, int? deduplicationDaysOld) {
    var name = deduplicationDaysOld switch {
      null => "deduplication-remembers-an-event-the-store-never-held",
      < DEDUPLICATION_RETENTION_DAYS => "a-lost-event-repaired-just-inside-the-deduplication-window",
      _ => "a-lost-event-repaired-just-past-the-deduplication-window",
    };
    var (pair, lost) = await _oneEventStreamAsync(name, connectionString, options);
    if (deduplicationDaysOld is null) {
      await EraFixtures.PurgeAsStuckInboxRowsAsync(pair.Harness, [lost]);
      return pair;
    }
    await EraFixtures.LoseFromTheInboxAsync(pair, [lost]);
    if (deduplicationDaysOld is < DEDUPLICATION_RETENTION_DAYS and int inside) {
      await EraFixtures.AgeDeduplicationWithinRetentionAsync(pair.Harness, [lost], inside);
    } else {
      await EraFixtures.AgeDeduplicationPastRetentionAsync(pair.Harness, [lost]);
    }
    return pair;
  }

  /// <summary>
  /// #3044: the consumer stored a stream of three events, and its copy of the first was removed later by a path that kept
  /// the deduplication row (a manual cleanup, a lost write, an event store restored apart from its deduplication).
  /// </summary>
  public static async Task<ConvergencePair> ConsumersCopyRemovedLaterAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, stream, delivered, _) = await _streamWithAGapAsync("the-consumers-copy-removed-later-then-repaired",
      connectionString, options, deliverTheGap: true);
    Guid? first = null;
    foreach (var id in delivered) {
      if (await TwoServiceHarness.CountAsync(pair.Harness.Origin,
            "SELECT count(*) FROM wh_event_store WHERE event_id = @e AND stream_id = @s AND version = 1", ("e", id), ("s", stream)) == 1) {
        first = id;
      }
    }
    await EraFixtures.RemoveConsumersCopiesKeepingDeduplicationAsync(pair, [first!.Value]);
    return pair;
  }

  /// <summary>
  /// #3044: the consumer holds a stream of five events from version 3 on and no recorded cut says why, as a store a release
  /// before 460 cut, or one that lost its first events, holds it; the upgrade's one-time classification has run over it.
  /// <list type="bullet">
  /// <item><see cref="StreamStartShape.LostTheOriginHoldsIt"/>: the consumer lost its copies of versions 1 and 2 (their
  /// deduplication rows kept); the origin holds them. Unknown at the upgrade; the origin's answer says lost, and repair
  /// resends them.</item>
  /// <item><see cref="StreamStartShape.CutWithItsArchive"/>: the consumer cut them and kept the cut's archive: truncated at
  /// the upgrade, from local evidence.</item>
  /// <item><see cref="StreamStartShape.CutTheOriginCutToo"/>: the consumer cut them and nothing here says so; the origin
  /// cut them too, recording its floor. Unknown at the upgrade; the origin's answer settles it truncated.</item>
  /// <item><see cref="StreamStartShape.NeitherSideRecordedIt"/>: both sides cut them and neither recorded it: unknown,
  /// reported once, and left for an operator.</item>
  /// <item><see cref="StreamStartShape.TheOriginPredatesTheQuestion"/>: as the origin-cut shape, the origin on a release that
  /// cannot answer: unknown and reported.</item>
  /// </list>
  /// </summary>
  public static async Task<ConvergencePair> StreamStartAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options, StreamStartShape shape) {
    var name = shape switch {
      StreamStartShape.LostTheOriginHoldsIt => "a-lost-first-event-the-upgrade-left-unknown-is-settled-by-its-origin",
      StreamStartShape.CutWithItsArchive => "a-cut-that-recorded-no-floor-is-told-by-its-archive",
      StreamStartShape.CutTheOriginCutToo => "a-cut-that-recorded-no-floor-the-origin-made-too",
      StreamStartShape.NeitherSideRecordedIt => "a-cut-neither-side-recorded-is-reported-for-an-operator",
      _ => "an-origin-that-predates-the-question-leaves-the-start-unknown",
    };
    var (pair, stream, delivered, _) = await _streamWithAGapAsync(name, connectionString, options, deliverTheGap: true);
    var h = pair.Harness;
    switch (shape) {
      case StreamStartShape.LostTheOriginHoldsIt:
        var prefix = new List<Guid>();
        foreach (var id in delivered) {
          if (await TwoServiceHarness.CountAsync(h.Origin,
                "SELECT count(*) FROM wh_event_store WHERE event_id = @e AND stream_id = @s AND version <= 2", ("e", id), ("s", stream)) == 1) {
            prefix.Add(id);
          }
        }
        await EraFixtures.RemoveConsumersCopiesKeepingDeduplicationAsync(pair, prefix);
        break;
      case StreamStartShape.CutWithItsArchive:
        await EraFixtures.CutWithoutAFloorAsync(h.Consumer, stream, 2, keepArchive: true);
        break;
      case StreamStartShape.CutTheOriginCutToo or StreamStartShape.TheOriginPredatesTheQuestion:
        await EraFixtures.CutWithoutAFloorAsync(h.Consumer, stream, 2, keepArchive: false);
        await _truncateOnOriginAsync(h, stream, 2);
        h.OriginPredatesStreamStarts = shape == StreamStartShape.TheOriginPredatesTheQuestion;
        break;
      default:
        await EraFixtures.CutWithoutAFloorAsync(h.Consumer, stream, 2, keepArchive: false);
        await EraFixtures.CutWithoutAFloorAsync(h.Origin, stream, 2, keepArchive: false);
        break;
    }
    await EraFixtures.ClassifyStreamStartsAsTheUpgradeDoesAsync(h);
    return pair;
  }

  /// <summary>The origin cuts a prefix of the stream through the engine's truncate, which records its floor.</summary>
  private static async Task _truncateOnOriginAsync(TwoServiceHarness h, Guid stream, long through) {
    if (await TwoServiceHarness.CountAsync(h.Origin,
          "SELECT count(*) FROM wh_truncate_stream_prefix(@s, @t, false) WHERE truncate_status = 'truncated'", ("s", stream), ("t", through)) != 1) {
      throw new InvalidOperationException($"the origin did not cut {stream} through {through}");
    }
  }

  /// <summary>
  /// #3044: the consumer archived a stream it held whole, and the deduplication rows of everything it holds are past
  /// retention. Another stream of the same type misses one event, past a bulk threshold lowered to it, so the origin
  /// redelivers the whole window, the archived stream's events with it: events the consumer holds, in its archive.
  /// </summary>
  public static async Task<ConvergencePair> ArchivedHistoryRedeliveredPastTheDeduplicationWindowAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var (pair, _, delivered, _) = await _streamWithAGapAsync("archived-history-redelivered-past-the-deduplication-window",
      connectionString, options, o => o.BulkBackfillThresholdEvents = 1);
    var h = pair.Harness;
    var archived = TrackedGuid.New().Value;
    var head = await EraFixtures.OriginHeadAsync(h);
    var ids = new List<Guid>();
    for (var n = 1; n <= 3; n++) {
      ids.Add(await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(archived, new EntryAppended(archived, n)), head + n));
    }
    _ = await h.DeliverAsync(ids, withStreamVersion: true);
    await EraFixtures.ArchiveOnConsumerAsync(h, archived);
    await EraFixtures.AgeDeduplicationPastRetentionAsync(h, [.. delivered, .. ids]);
    return pair;
  }

  /// <summary>
  /// #3044: the consumer's store was restored from a backup taken partway through the origin's history: it holds, and
  /// deduplication remembers, only what it had received by then, while the origin carried on and wrote the rest, which
  /// it had already delivered once (to the store the backup replaced).
  /// </summary>
  public static async Task<ConvergencePair> ConsumerRestoredFromAnEarlierBackupAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("consumer-restored-from-an-earlier-backup", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    Guid[] streams = [.. Enumerable.Range(0, 4).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, 42, n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)),
      emitted);
    var backupPoint = emitted.Count / 2;
    _ = await h.DeliverAsync([.. emitted.Take(backupPoint)], withStreamVersion: true);
    return pair;
  }

  /// <summary>
  /// An origin's history of one entry type, epoch width 10: fillers, one stream holding a single event at B+5, fillers to
  /// B+12. Every event but the single one is delivered with its position and stream version. Returns the single event.
  /// </summary>
  private static async Task<(ConvergencePair Pair, Guid Single)> _oneEventStreamAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(name, connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var single = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b + 4, filler, delivered);
    var id = await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(single, new EntryAppended(single, 1)), b + 5);
    await EraFixtures.FillToAsync(h, b + 12, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    return (pair, id);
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
  /// The shape <see cref="LegacyChildrenAsync"/> describes, before any duplicate: fillers to B, a workflow step's composite
  /// emitting three children of one stream at B+1 to B+3 under the ids current builds derive, fillers to B+22, every filler
  /// delivered with its position, and the children held by the consumer under the ids it derived before #2266.
  /// </summary>
  private static async Task<(ConvergencePair Pair, Guid Stream, List<Guid> Copies, Guid[] Held)> _legacyChildrenAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    string[] types = [step, ConvergenceEmit.TypeOf<EntryAppended>()];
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
    return (pair, stream, [.. copies], held);
  }

  /// <summary>
  /// #3046: an origin's history of two types, epoch width 10, filled to 132 like
  /// <see cref="OriginWithHistoryLongerThanOneAuditAsync"/>: every third event a step, the rest entries, each type on streams of
  /// its own. The consumer consumes the entries only, and is delivered them.
  /// </summary>
  public static async Task<ConvergencePair> OriginWithATypeTheConsumerDoesNotConsumeAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    // The consumer keeps only what it consumes, as a deployed one does: what it keeps is what it compares.
    var pair = await ConvergencePair.CreateAsync("origin-rewriting-a-type-not-consumed", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH, consumerKeepsOnlyConsumed: true);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    // Each type on streams of its own, so a reclassification converts the steps' streams whole.
    Guid[] streams = [.. Enumerable.Range(0, 10).Select(_ => TrackedGuid.New().Value)];
    Guid[] stepStreams = [.. Enumerable.Range(0, 4).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    var entries = new List<Guid>();
    await EraFixtures.FillToAsync(h, 132, n => n % 3 == 0
      ? ConvergenceEmit.Of(stepStreams[n % stepStreams.Length], new StepRecorded(stepStreams[n % stepStreams.Length], n))
      : ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    for (var n = 0; n < emitted.Count; n++) {
      if (n % 3 != 0) {
        entries.Add(emitted[n]);
      }
    }
    _ = await h.DeliverInBatchesAsync(entries, withStreamVersion: true);
    return pair;
  }

  /// <summary>
  /// #3354: durable entries with the framework's own ephemeral events between them, each occurrence on a stream of its own
  /// (a rewind's two events share one), all delivered to the consumer with their positions.
  /// </summary>
  public static async Task<ConvergencePair> FrameworkEphemeralStreamsAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("framework-ephemeral-streams", connectionString, options, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var entries = TrackedGuid.New().Value;
    var rewind = Guid.Empty;
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, 52, n => {
      switch (n % 5) {
        case 1:
          rewind = TrackedGuid.New().Value;
          return new TwoServiceEmit(rewind, _frameworkType("PerspectiveRewindStarted"), EPHEMERAL, null, "{}", null);
        case 2:
          return new TwoServiceEmit(rewind == Guid.Empty ? TrackedGuid.New().Value : rewind,
            _frameworkType("PerspectiveRewindCompleted"), EPHEMERAL, null, "{}", null);
        case 3:
          return new TwoServiceEmit(TrackedGuid.New().Value, _frameworkType("PerspectiveRebuildCompleted"), EPHEMERAL, null, "{}", null);
        default:
          return ConvergenceEmit.Of(entries, new EntryAppended(entries, n));
      }
    }, emitted);
    _ = await h.DeliverInBatchesAsync(emitted, withStreamVersion: true);
    // Durable events last, on each side: a pointer holding a store's highest position is kept until a later event settles,
    // and the consumer orders what it stores in one batch by stream.
    var last = new List<Guid>();
    await EraFixtures.FillToAsync(h, 55, n => ConvergenceEmit.Of(entries, new EntryAppended(entries, 100 + n)), last);
    _ = await h.DeliverInBatchesAsync(last, withStreamVersion: true);
    return pair;
  }

  private static string _frameworkType(string name) => $"Whizbang.Core.Events.System.{name}, Whizbang.Core";

  /// <summary>
  /// An origin's history of one entry type, epoch width 10: fillers, then a stream of five entries at B+1 to B+5, then
  /// fillers to B+12. Every event is delivered with its position and stream version except the stream's third entry.
  /// </summary>
  private static async Task<(ConvergencePair Pair, Guid Stream, List<Guid> Delivered, Guid Missing)> _streamWithAGapAsync(
      string name, string connectionString, DbContextOptions<WorkCoordinationDbContext> options,
      Action<Whizbang.Core.Messaging.StreamIntegrityOptions>? configure = null, bool deliverTheGap = false, bool objectArchives = false) {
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
      if (n == 3 && !deliverTheGap) {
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

/// <summary>#3044: the shapes of a stream whose start no recorded cut explains (<see cref="ConvergenceScenarios.StreamStartAsync"/>).</summary>
internal enum StreamStartShape {
  /// <summary>The consumer lost its first events; the origin holds them.</summary>
  LostTheOriginHoldsIt,

  /// <summary>The consumer cut them and kept the cut's archive.</summary>
  CutWithItsArchive,

  /// <summary>The consumer cut them, recording nothing; the origin cut them too, recording its floor.</summary>
  CutTheOriginCutToo,

  /// <summary>Both sides cut them and neither recorded it.</summary>
  NeitherSideRecordedIt,

  /// <summary>As <see cref="CutTheOriginCutToo"/>, with the origin on a release that cannot answer the question.</summary>
  TheOriginPredatesTheQuestion,
}
