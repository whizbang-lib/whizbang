// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The historical data eras (#3010): shapes an earlier release wrote that the current one no longer writes, and that every
/// integrity mechanism must still meet. Derived from the migration history and the issues that found them, and checked by
/// machine: every column a later migration added to a history table (<see cref="IntegrityEraDerivation"/>) and every
/// maintenance step that settles old data (<see cref="IntegrityEntryPoints"/>) names the era it closes or says why it
/// closes none, and the guards fail on one that does not.
/// </summary>
internal enum IntegrityEra {
  /// <summary>Commit sequences stamped before migration 197, unrelated to stream versions (#1352, #2994).</summary>
  CommitSequencesBeforeMigration197,

  /// <summary>Received events with no origin stream version (before #2800, migrations 912 and 913).</summary>
  ReceivedWithoutOriginStreamVersion,

  /// <summary>Received events held without their origin's position (an origin that sent none; #2544).</summary>
  ReceivedWithoutOriginPosition,

  /// <summary>Composite children held under the id a receiver derived before #2266 (boundary in migration 984; #2962).</summary>
  LegacyCompositeChildIds,

  /// <summary>Streams purged by their disposition before migration 1175 kept per-event positions (#2967, #2979).</summary>
  PurgedBeforePositionsKept,

  /// <summary>Events archived to an object store before migration 800 kept their positions (#2701, #2708).</summary>
  ObjectArchivesBeforePositionsKept,

  /// <summary>A consumer archived a stream while it still lacked some of the origin's events of it (#2993, #2969).</summary>
  StreamsArchivedBeforeHistoryArrived,

  /// <summary>Deduplication rows purged past <c>dedup_retention_days</c>, so a redelivery is a first observation (#3007).</summary>
  DeduplicationRowsPastRetention,

  /// <summary>Duplicates held under an id the origin never stored, excluded from integrity by rule or operator (#2818).</summary>
  IntegrityExcludedDuplicates,

  /// <summary>Events a service wrote itself, stored under another origin before migration 594 (#2573).</summary>
  WrittenHereUnderAnotherOrigin,

  /// <summary>Received events recorded under an origin that does not own their type (#2116).</summary>
  MisattributedOrigin,

  /// <summary>History the origin archived before the consumer received it (#2970).</summary>
  OriginHistoryOnlyInArchive,

  /// <summary>Received events stored with no origin at all, as a release before origins were recorded did (#2008).</summary>
  ReceivedWithoutOrigin,

  /// <summary>Streams cut or archived before a cut carried their digest (before migration 460).</summary>
  ArchivedBeforeCutsCarriedDigest,

  /// <summary>Streams purged before a purge left a marker (PurgeMarkerBackfillStep).</summary>
  PurgedBeforeMarkersKept,

  /// <summary>Received streams stored out of their origin's order (#1627, #1629).</summary>
  ReceivedStreamsOutOfOriginOrder,

  /// <summary>History a superseding type stored before it was declared superseding (#2110).</summary>
  SupersedingHistoryBeforeDeclaration,

  /// <summary>Superseding events stored before their key's place was recorded (before migration 461).</summary>
  SupersedingPlacesBeforeMigration461,

  /// <summary>History an ephemeral type stored before it was declared ephemeral (#2206).</summary>
  EphemeralHistoryBeforeDeclaration,

  /// <summary>Streams stored before lifecycle rows were kept (StreamLifecycleBackfillMaintenanceStep).</summary>
  StreamsBeforeLifecycleRows,

  /// <summary>Stream digests folded before their id lanes were kept (before migration 336).</summary>
  DigestsBeforeIdLanes,

  /// <summary>A consumer's events stored on the origin under the consumer's lane by an earlier release's repair (#2943).</summary>
  OriginLaneSplitByEarlierRepair,

  /// <summary>
  /// A stream restored after its carried detail rolled off, by the restore before migration 1255 (#3037, #3072): its bucket
  /// and its sealed epochs count its events twice.
  /// </summary>
  RestoredAfterRollOffUnderTheLegacyUncarry,

  /// <summary>
  /// Received events cut without positions, some placed, then restored under the legacy uncarry, which left their removal
  /// at epoch -1 or at their placed epoch while they were held live (#3074, #3072).
  /// </summary>
  ReceivedUnpositionedArchivedThenRestoredUnderTheLegacyUncarry,

  /// <summary>
  /// A received event held under an id that differs from the one its origin stored only in the trailing counter bits: both
  /// v7 ids of the same millisecond and random-a, at the same stream, origin position and type (#3163).
  /// </summary>
  ReceivedUnderASiblingId,
}

/// <summary>Where an era can be recognized.</summary>
internal enum EraSide {
  /// <summary>In the origin's store alone.</summary>
  Origin,

  /// <summary>In the consumer's store alone.</summary>
  Consumer,

  /// <summary>Only by comparing the two stores: the census names it (<see cref="EraDefinition.CensusKinds"/>).</summary>
  Pair,
}

/// <summary>One era: what an older release wrote, where the change that stopped it is, and how to recognize it in data.</summary>
/// <param name="Era">The era.</param>
/// <param name="Boundary">The migration or change after which the shape is no longer written.</param>
/// <param name="Issues">The issues that describe it.</param>
/// <param name="OlderReleaseWrote">What an older release wrote.</param>
/// <param name="RecognizedOn">Where it is recognized.</param>
/// <param name="RecognizeSql">A count of the rows of the era on <paramref name="RecognizedOn"/>'s store; null for a
/// <see cref="EraSide.Pair"/> era.</param>
/// <param name="CensusKinds">For a pair era, the census kinds it shows as.</param>
/// <param name="Fixture">The <see cref="EraFixtures"/> method that writes it; null when no fixture can yet, with the reason
/// in <paramref name="NoFixtureBecause"/>.</param>
/// <param name="NoFixtureBecause">Why there is no fixture.</param>
/// <param name="NotRecognizableBecause">Why no query over one store recognizes it, when <paramref name="RecognizeSql"/> is null
/// and it is not a pair era.</param>
internal sealed record EraDefinition(
    IntegrityEra Era, string Boundary, string Issues, string OlderReleaseWrote, EraSide RecognizedOn, string? RecognizeSql,
    IReadOnlyList<BlockerKind> CensusKinds, string? Fixture, string? NoFixtureBecause = null, string? NotRecognizableBecause = null);

/// <summary>The era list (#3010), machine-readable: <see cref="All"/> holds one definition per <see cref="IntegrityEra"/>.</summary>
internal static class IntegrityEras {
  /// <summary>Every era's definition.</summary>
  public static IReadOnlyList<EraDefinition> All { get; } = [
    new(IntegrityEra.CommitSequencesBeforeMigration197, "migration 197", "#1352, #2994",
      "Commit sequences stamped in an order unrelated to the stream: within one stream, a later version can carry a lower sequence.",
      EraSide.Origin,
      """
      SELECT count(*) FROM wh_event_store a JOIN wh_event_store b ON b.stream_id = a.stream_id
      WHERE a.origin_service_id IS NULL AND b.origin_service_id IS NULL
        AND a.version < b.version AND a.commit_sequence > b.commit_sequence
      """,
      [], nameof(EraFixtures.InvertStampsAsBeforeMigration197Async)),
    new(IntegrityEra.ReceivedWithoutOriginStreamVersion, "migrations 912 and 913 (#2800)", "#2800, #2817, #2994",
      "Received events stored with no origin stream version: the wire did not carry it.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE origin_service_id IS NOT NULL AND origin_stream_version IS NULL",
      [], nameof(EraFixtures.DeliverWithoutOriginStreamVersionAsync)),
    new(IntegrityEra.ReceivedWithoutOriginPosition, "the origin-position fill (#2544)", "#2544, #2379",
      "Received events stored without their origin's commit sequence: the origin sent none.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE origin_service_id IS NOT NULL AND origin_commit_sequence IS NULL",
      [], nameof(EraFixtures.DeliverWithoutOriginPositionAsync)),
    new(IntegrityEra.LegacyCompositeChildIds, "#2266 (boundary recorded by migration 984)", "#2266, #2868, #2962, #2991, #3035",
      "A receiver derived a composite child's id from the composite, the ordinal and its own build's versioned type name; "
      + "the origin stored the child under the id current builds derive, its first hop naming the inbound command.",
      EraSide.Pair, null,
      [BlockerKind.LegacyChildUnplaced, BlockerKind.LegacyChildUnplacedBesideExcludedDuplicate, BlockerKind.LegacyChildPlacedUnderItsLegacyId],
      nameof(EraFixtures.HoldChildrenUnderLegacyIdsAsync)),
    new(IntegrityEra.PurgedBeforePositionsKept, "migration 1175", "#2967, #2979",
      "A stream purged by its disposition: events deleted, digest carried, no per-event position kept.",
      EraSide.Origin,
      """
      SELECT count(*) FROM wh_stream_purge_markers m
      WHERE NOT EXISTS (SELECT 1 FROM wh_purged_event_positions p WHERE p.stream_id = m.stream_id)
      """,
      [], nameof(EraFixtures.PurgeBeforePositionsWereKeptAsync)),
    new(IntegrityEra.ObjectArchivesBeforePositionsKept, "migration 800 (indexed by migration 908)", "#2701, #2708, #2727, #2932, #3034",
      "Events archived to an object store with no position index: the manifest names the object, not where each event stood.",
      EraSide.Origin,
      "SELECT count(*) FROM wh_archive_manifest WHERE NOT positions_indexed",
      [], nameof(EraFixtures.ArchiveToObjectsBeforePositionsWereKeptAsync)),
    new(IntegrityEra.StreamsArchivedBeforeHistoryArrived, "none: still written", "#2993, #2969, #2965",
      "A consumer archived a stream while it lacked some of the origin's events of it.",
      EraSide.Pair, null, [BlockerKind.MissingFromArchivedStream], nameof(EraFixtures.ArchiveOnConsumerAsync)),
    new(IntegrityEra.DeduplicationRowsPastRetention, "none: retention keeps purging", "#3007",
      "Deduplication rows of stored events purged past dedup_retention_days, so a redelivery is a first observation.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_event_store e
      WHERE e.origin_service_id IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM wh_message_deduplication d WHERE d.message_id = e.event_id)
      """,
      [], nameof(EraFixtures.AgeDeduplicationPastRetentionAsync)),
    new(IntegrityEra.IntegrityExcludedDuplicates, "migration 910 (#2818 rule)", "#2818, #2991",
      "A duplicate stored under an id the origin never stored, beside the origin's copy, excluded from integrity.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_integrity_exclusions",
      [], nameof(EraFixtures.ExcludeAsDuplicateByRuleAsync)),
    new(IntegrityEra.WrittenHereUnderAnotherOrigin, "migration 594", "#2573",
      "Events a service wrote itself, recorded in its own store as received from another service.",
      EraSide.Pair, null, [BlockerKind.UnknownToOrigin], nameof(EraFixtures.RecordOwnEventUnderAnotherOriginAsync)),
    new(IntegrityEra.MisattributedOrigin, "#2116 (correction step)", "#2116",
      "Received events of one type recorded under more than one origin, one of which does not own the type.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM (
        SELECT event_type FROM wh_event_store WHERE origin_service_id IS NOT NULL
        GROUP BY event_type HAVING count(DISTINCT origin_service_id) > 1) x
      """,
      [], nameof(EraFixtures.MisattributeToAnotherOriginAsync)),
    new(IntegrityEra.OriginHistoryOnlyInArchive, "none: still written", "#2970, #3034",
      "History the origin archived before a consumer received it: the origin holds it only in its archive.",
      EraSide.Origin,
      "SELECT count(*) FROM wh_event_archive WHERE origin_service_id IS NULL",
      [], nameof(EraFixtures.ArchiveOnOriginAsync)),
    new(IntegrityEra.ReceivedWithoutOrigin, "migration 325 (#2008)", "#2008",
      "Received events stored with no origin and no origin position; only their first hop names the service that wrote them.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_event_store e JOIN wh_event_body b ON b.event_id = e.event_id
      WHERE e.origin_service_id IS NULL
        AND NULLIF(btrim(b.metadata -> 'Hops' -> 0 -> 'si' ->> 'sn'), '') IS NOT NULL
        AND lower(btrim(b.metadata -> 'Hops' -> 0 -> 'si' ->> 'sn'))
            IS DISTINCT FROM lower((SELECT service_name FROM wh_service_config LIMIT 1))
      """,
      [], nameof(EraFixtures.StripOriginsAsReceivedBeforeOriginsWereKeptAsync)),
    new(IntegrityEra.ArchivedBeforeCutsCarriedDigest, "migration 460", "#2363",
      "A stream cut or archived without carrying its digest: its folds lost the events it removed.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_stream_lifecycle l
      WHERE l.state = 'Archived'
        AND NOT EXISTS (SELECT 1 FROM wh_stream_digests d WHERE d.stream_id = l.stream_id AND COALESCE(d.carried_count, 0) > 0)
      """,
      [], nameof(EraFixtures.ArchiveBeforeCutsCarriedTheirDigestAsync)),
    new(IntegrityEra.PurgedBeforeMarkersKept, "PurgeMarkerBackfillStep", "#2967",
      "A purge recorded in the purge audit with no marker for its stream.",
      EraSide.Origin,
      """
      SELECT count(*) FROM wh_stream_purge_audit a CROSS JOIN LATERAL unnest(a.stream_ids) AS s(id)
      WHERE NOT EXISTS (SELECT 1 FROM wh_stream_purge_markers m WHERE m.stream_id = s.id)
      """,
      [], nameof(EraFixtures.PurgeBeforeMarkersWereKeptAsync)),
    new(IntegrityEra.ReceivedStreamsOutOfOriginOrder, "ReceivedStreamResequenceStep (#1629)", "#1627, #1629, #2994",
      "A received stream stored in an order its origin did not write it in.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_event_store a JOIN wh_event_store b
        ON b.stream_id = a.stream_id AND b.origin_service_id = a.origin_service_id
      WHERE a.origin_service_id IS NOT NULL AND a.version < b.version AND a.origin_commit_sequence > b.origin_commit_sequence
      """,
      [], nameof(EraFixtures.DeliverAfterALaterEventAsync)),
    new(IntegrityEra.SupersedingHistoryBeforeDeclaration, "SupersedingHistoryReconcileStep (#2110)", "#2110",
      "Events of a type stored before the type was declared superseding: no key, every one counted.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE event_type = '" + ConvergenceEmit.TypeOf<SupersedingProbeEmbedded>() + "' AND supersede_key IS NULL",
      [], nameof(EraFixtures.StoreSupersedingHistoryBeforeItsDeclarationAsync), null,
      "in a real store, against the catalog's declarations; here, against the harness's declared superseding type"),
    new(IntegrityEra.SupersedingPlacesBeforeMigration461, "migration 461", "#2865",
      "Superseding events stored with a key and no recorded place for it.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE supersede_key IS NOT NULL AND supersede_slot_at IS NULL",
      [], nameof(EraFixtures.HoldASupersedingEventWithoutItsPlaceAsync)),
    new(IntegrityEra.EphemeralHistoryBeforeDeclaration, "EphemeralHistoryReclassifyStep (#2206)", "#2206",
      "Events of a type stored before the type was declared ephemeral: durable rows the folds count.",
      EraSide.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE event_type = '" + ConvergenceEmit.TypeOf<PresenceNoted>() + "' AND COALESCE(flags, 0) & 8 = 0",
      [], nameof(EraFixtures.StorePresenceBeforeItWasDeclaredEphemeralAsync), null,
      "in a real store, against the catalog's declarations; here, against the harness's declared ephemeral type"),
    new(IntegrityEra.StreamsBeforeLifecycleRows, "StreamLifecycleBackfillMaintenanceStep", "#1734",
      "Streams with events and no lifecycle row, so nothing records whether they are archived.",
      EraSide.Consumer,
      """
      SELECT count(DISTINCT e.stream_id) FROM wh_event_store e
      WHERE NOT EXISTS (SELECT 1 FROM wh_stream_lifecycle l WHERE l.stream_id = e.stream_id)
      """,
      [], nameof(EraFixtures.RemoveLifecycleRowsAsync)),
    new(IntegrityEra.DigestsBeforeIdLanes, "migration 336", "#2363",
      "Stream digests with no id lanes, folded before they were kept.",
      EraSide.Consumer, "SELECT count(*) FROM wh_stream_digests WHERE id_lo IS NULL", [], nameof(EraFixtures.RemoveIdLanesAsync)),
    new(IntegrityEra.OriginLaneSplitByEarlierRepair, "migration 1036 (#2943)", "#2943",
      "An origin holding events it wrote under a consumer's lane, stored there by an earlier release's repair.",
      EraSide.Origin,
      "SELECT count(*) FROM wh_event_store WHERE origin_service_id IS NOT NULL AND origin_commit_sequence IS NULL",
      [], nameof(EraFixtures.RecordOwnEventsAsReceivedAsync)),
    new(IntegrityEra.RestoredAfterRollOffUnderTheLegacyUncarry, "migration 1255", "#3037, #3072",
      "A stream restored after its carried detail rolled off, by the restore before 1255: it folded the events into the "
      + "bucket a second time and left them in their epochs' removed part, so the bucket and the sealed epochs count them twice.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_stream_digests d
      WHERE d.carried_lo IS NULL AND d.carried_at IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM wh_event_archive a WHERE a.stream_id = d.stream_id)
        AND d.event_count > (
          SELECT count(*) FROM wh_event_store e
          WHERE e.stream_id = d.stream_id AND e.event_type = d.event_type
            AND COALESCE(e.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid) = d.origin_service_id)
      """,
      [], nameof(EraFixtures.RestoreAfterRollOffUnderTheLegacyUncarryAsync)),
    new(IntegrityEra.ReceivedUnpositionedArchivedThenRestoredUnderTheLegacyUncarry, "migrations 801 and 1255", "#3074, #3072",
      "Received events a cut carried to epoch -1 without their positions, some later placed into their epochs, restored by "
      + "the restore before 1255: the events are held live, counted twice in their buckets, and still counted as removed at "
      + "epoch -1 or at the epoch they were placed in, whatever position the fill gave them since.",
      EraSide.Consumer,
      """
      SELECT count(*) FROM wh_digest_epoch_removed r
      WHERE r.origin_service_id <> '00000000-0000-0000-0000-000000000000'::uuid
        AND EXISTS (
          SELECT 1 FROM wh_stream_digests d
          WHERE d.origin_service_id = r.origin_service_id AND d.scope_tenant = r.scope_tenant AND d.event_type = r.event_type
            AND d.carried_lo IS NULL AND d.carried_at IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM wh_event_archive a WHERE a.stream_id = d.stream_id)
            AND d.event_count > (
              SELECT count(*) FROM wh_event_store e
              WHERE e.stream_id = d.stream_id AND e.event_type = d.event_type AND e.origin_service_id = d.origin_service_id))
      """,
      [], nameof(EraFixtures.ReceiveUnpositionedArchiveAndRestoreUnderTheLegacyUncarryAsync)),
    new(IntegrityEra.ReceivedUnderASiblingId, "none yet: the release that split the ids is still to be found (#3163)", "#3163",
      "A release minted two ids for one event in the same instant: the receiver was sent one and the origin stored the other, "
      + "v7 ids of the same millisecond and random-a that differ only in their trailing counter bits, at the same stream, "
      + "origin position and type.",
      EraSide.Pair, null, [BlockerKind.ReceivedUnderASiblingId], nameof(EraFixtures.DeliverUnderASiblingIdAsync)),
  ];
}
