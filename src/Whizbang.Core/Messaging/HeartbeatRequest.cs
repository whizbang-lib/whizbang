// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Parameters for <see cref="IWorkCoordinator.RecordHeartbeatAsync"/>.
/// Decoupled from the polling-loop call so the heartbeat timer can fire on its own
/// cadence independent of work claim cadence.
/// </summary>
/// <param name="InstanceId">This service instance's identity.</param>
/// <param name="ServiceName">Service name (used for diagnostics and cross-instance grouping).</param>
/// <param name="HostName">Pod / host name.</param>
/// <param name="ProcessId">OS process id.</param>
/// <param name="Metadata">Optional metadata blob; defaults to empty object.</param>
/// <param name="LifecyclePhase">
/// The instance's current lifecycle phase as text, or null to leave the registry's value alone.
/// The heartbeat carries it so a row created before the first phase transition landed (a fallback
/// insert by the claim path) is backfilled on the next beat instead of staying blank.
/// </param>
/// <param name="LibraryVersion">The library version the instance runs, or null to leave the registry's value alone.</param>
/// <param name="StaleThresholdSeconds">
/// How stale a peer's heartbeat row may be before this beat's opportunistic reap treats the peer
/// as dead. Derived from the writer's cadence (see <c>HeartbeatLivenessThreshold</c>); null keeps
/// the SQL default.
/// </param>
/// <param name="ConnectionMode">
/// How the instance reaches the database, recorded at registration so the partition assigner judges its liveness by
/// the right signal (#1254); null leaves the recorded mode alone.
/// </param>
/// <param name="ApplicationVersion">
/// The application version the instance runs, as recorded (<see cref="Whizbang.Core.Versioning.ApplicationVersion.Recorded"/>),
/// or null when it is unknown or to leave the registry's value alone (#2027).
/// </param>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
/// <docs>data/event-store#trim-gate</docs>
public sealed record HeartbeatRequest(
  Guid InstanceId,
  string ServiceName,
  string HostName,
  int ProcessId,
  JsonElement? Metadata = null,
  string? LifecyclePhase = null,
  string? LibraryVersion = null,
  int? StaleThresholdSeconds = null,
  Whizbang.Core.Workers.InstanceConnectionMode? ConnectionMode = null,
  string? ApplicationVersion = null) {
  /// <summary>
  /// The key in the registry row's metadata (<c>wh_service_instances.metadata</c>) that says which stored forms this
  /// instance reads (#2323). A release before it writes none, which the trim gate reads as "cannot read trimmed rows".
  /// </summary>
  /// <docs>data/event-store#trim-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  public const string STORED_FORM_LEVEL_KEY = "stored_form_level";

  /// <summary>
  /// The stored form level this build reads. Each level reads everything the levels below it read:
  /// <list type="bullet">
  ///   <item>1 reads stored metadata that leaves out the message id and hop scope its row holds (#2323);</item>
  ///   <item>2 reads event bodies whose vectors are stored packed binary32 (#2625).</item>
  /// </list>
  /// Frozen at 2: one number shared by unrelated features couples them, so two features that each raised it would collide
  /// silently in a merge and a release could not say it carries one but not the other. A later feature that waits for the
  /// whole fleet announces itself under a marker of its own, as <see cref="PARTITION_OWNERSHIP_LEVEL_KEY"/> and
  /// <see cref="STRONG_ID_DOCUMENT_LEVEL_KEY"/> do.
  /// </summary>
  /// <docs>data/event-store#trim-gate</docs>
  /// <docs>data/event-store#packing-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StoredFormLevel_IsTwo_AndFrozen_AtTheLevelThatReadsPackedVectorsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/HeartbeatMarkerGateGuardTests.cs:NoTwoFeatures_GateOnTheSameMarkerAsync</tests>
  public const int STORED_FORM_LEVEL = 2;

  /// <summary>
  /// The key in the registry row's metadata that says which strong-id document forms this instance reads (#2518). A
  /// release before it writes none, which the strong-id gate reads as "cannot read a strongly-typed id stored as its UUID
  /// string". Strong ids gate on this marker alone, not on <see cref="STORED_FORM_LEVEL_KEY"/>.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StrongIdDocumentLevel_IsOne_TheLevelThatReadsStrongIdsAsUuidStringsAsync</tests>
  public const string STRONG_ID_DOCUMENT_LEVEL_KEY = "strong_id_document_level";

  /// <summary>
  /// The strong-id document level this build reads: 1 reads a strongly-typed id inside a perspective document stored as
  /// its UUID string (#2518). Monotonic: a later strong-id document form raises it, never this one.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StrongIdDocumentLevel_IsOne_TheLevelThatReadsStrongIdsAsUuidStringsAsync</tests>
  public const int STRONG_ID_DOCUMENT_LEVEL = 1;

  /// <summary>
  /// The key in the registry row's metadata that says this instance writes a strongly-typed id inside a perspective
  /// document as its UUID string (#2518), present with the value <see cref="STRONG_ID_DOCUMENT_FORM_UUID_STRING"/> once
  /// it does (<see cref="Whizbang.Core.Perspectives.WhizbangIdDocumentForm"/>). The stored-form rewrite starts only once
  /// every live instance says so, so no instance writes the object form behind it.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:MetadataJson_SaysItWritesUuidStrings_OnlyOnceItDoesAsync</tests>
  public const string STRONG_ID_DOCUMENT_FORM_KEY = "strong_id_document_form";

  /// <summary>The value of <see cref="STRONG_ID_DOCUMENT_FORM_KEY"/> for an instance that writes the UUID string.</summary>
  public const string STRONG_ID_DOCUMENT_FORM_UUID_STRING = "uuid-string";

  /// <summary>
  /// The key in the registry row's metadata (<c>wh_service_instances.metadata</c>) that says which partition ownership
  /// modes this instance supports (#2555). A release before it writes none, which the ownership switch reads as "claims
  /// only by the stored owner and its rank".
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PartitionOwnershipLevel_IsOne_TheLevelThatSupportsOwnershipByMapAsync</tests>
  public const string PARTITION_OWNERSHIP_LEVEL_KEY = "partition_ownership_level";

  /// <summary>
  /// The partition ownership level this build supports: 1 claims through the partition ownership table when the
  /// service's switch is on (#2555). Monotonic: a later ownership protocol raises it, never this one.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PartitionOwnershipLevel_IsOne_TheLevelThatSupportsOwnershipByMapAsync</tests>
  public const int PARTITION_OWNERSHIP_LEVEL = 1;

  /// <summary>
  /// The key in the registry row's metadata that says this instance reads and writes read models through their read
  /// contracts (#2773): it writes each read model's store and never its contract view. A release before it writes none,
  /// which the read contract window reads as "may still write the read model's name", so the contracts stay writable.
  /// </summary>
  /// <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:ReadContractLevel_IsOne_TheLevelThatReadsReadContractsAsync</tests>
  public const string READ_CONTRACT_LEVEL_KEY = "read_contract_level";

  /// <summary>
  /// The read contract level this build supports: 1 writes every read model's store and reads its contract (#2773).
  /// Monotonic: a later read contract form raises it, never this one.
  /// </summary>
  /// <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:ReadContractLevel_IsOne_TheLevelThatReadsReadContractsAsync</tests>
  public const int READ_CONTRACT_LEVEL = 1;

  /// <summary>
  /// The key in the registry row's metadata that says which stream order rules this instance folds a received stream by
  /// (#2994). A release before it writes none, which the stream order gate reads as "folds by rule 1": the origin's commit
  /// sequence first.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StreamOrderLevel_IsOne_TheLevelThatOrdersByOriginStreamVersionAsync</tests>
  public const string STREAM_ORDER_LEVEL_KEY = "stream_order_level";

  /// <summary>
  /// The stream order level this build supports: 1 folds, stores and re-sequences one origin's events by their origin
  /// stream version once the store's rule is 2 (<see cref="Whizbang.Core.Perspectives.StreamOrderRule.VersionFirst"/>,
  /// #2994). Monotonic: a later stream order rule raises it, never this one.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StreamOrderLevel_IsOne_TheLevelThatOrdersByOriginStreamVersionAsync</tests>
  public const int STREAM_ORDER_LEVEL = 1;

  /// <summary>
  /// The key in the registry row's metadata that says this instance keeps perspective record lives (#3063): it reads
  /// live records by <c>(id, deleted_id)</c> and never updates a deleted record as live. A release before it writes none,
  /// which the perspective lives gate reads as "an earlier release is live".
  /// </summary>
  /// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PerspectiveLivesLevel_IsOne_TheLevelThatKeepsPerspectiveLivesAsync</tests>
  public const string PERSPECTIVE_LIVES_LEVEL_KEY = "perspective_lives_level";

  /// <summary>
  /// The key in the registry row's metadata that says this instance stamps the records a collective apply reaches (#3028).
  /// A release before it writes none, which the collective stamping gate reads as "an earlier release is live".
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:CollectiveStampingLevel_IsOne_TheLevelThatStampsCollectiveAppliesAsync</tests>
  public const string COLLECTIVE_STAMPING_LEVEL_KEY = "collective_stamping_level";

  /// <summary>The collective stamping level this build supports: 1 stamps every record a collective apply reaches (#3028).</summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:CollectiveStampingLevel_IsOne_TheLevelThatStampsCollectiveAppliesAsync</tests>
  public const int COLLECTIVE_STAMPING_LEVEL = 1;

  /// <summary>The perspective lives level this build supports: 1 keeps a stream's records by <c>(id, deleted_id)</c> (#3063).</summary>
  /// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PerspectiveLivesLevel_IsOne_TheLevelThatKeepsPerspectiveLivesAsync</tests>
  public const int PERSPECTIVE_LIVES_LEVEL = 1;

  /// <summary>
  /// The key in the registry row's metadata that says this instance's integrity capability level (#3087): the level its
  /// driver registered, as <see cref="Whizbang.Core.Addressing.IntegrityCapability.LevelOf"/> reads it, the same level its
  /// addressed-delivery hello announces. A release before it writes none, which reads as
  /// <see cref="Whizbang.Core.Addressing.IntegrityCapability.NONE"/>. Reported, never gated on: the fleet section of the
  /// startup status shows it per instance, and <c>whizbang.stream_integrity.instances_by_level</c> counts the live instances
  /// at each level.
  /// </summary>
  /// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:IntegrityLevel_IsTheLevelTheDriverPasses_NegotiatedAndNeverTheCallersAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/HeartbeatMarkerGateGuardTests.cs:AReportedMarker_IsReadOnlyWhereDeclared_AndNeverGatedOnAsync</tests>
  public const string INTEGRITY_LEVEL_KEY = "integrity_level";

  /// <summary>
  /// The metadata key of the largest shared vector field state number this instance has read (#2631,
  /// <see cref="Whizbang.Core.Perspectives.SharedVectorFields.ObservedSequence"/>, which the driver passes to
  /// <see cref="MetadataJson(long)"/> for the store it beats in): a field turned off has its read view
  /// and vector table dropped only once every live instance reports at least the number of the state that settled it.
  /// </summary>
  /// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SharedVectorFieldsTests.cs:TheHeartbeat_ReportsTheNumberItIsGiven_InPlaceOfTheCallersOwnAsync</tests>
  public const string SHARED_VECTOR_FIELDS_OBSERVED_KEY = "shared_vector_fields_observed";

  /// <summary>
  /// The key in the registry row's metadata that says what this instance's perspectives read (#3478): the digest of its
  /// (perspective, event type) pairs (<see cref="Whizbang.Core.Perspectives.PerspectiveReads"/>). A release before it, or a
  /// host without perspectives, writes none. Queued rows no perspective reads are removed only while every live instance of
  /// the service announces one and the same digest, so an instance that says nothing holds the removal back.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PerspectiveReads_AreAnnouncedWhenTheInstanceHasSome_AndNeverTheCallersAsync</tests>
  public const string PERSPECTIVE_READS_KEY = "perspective_reads";

  /// <summary>The digest announced under <see cref="PERSPECTIVE_READS_KEY"/>; null announces none.</summary>
  /// <docs>fundamentals/perspectives/rewind#event-types-no-longer-read</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:PerspectiveReads_AreAnnouncedWhenTheInstanceHasSome_AndNeverTheCallersAsync</tests>
  public string? PerspectiveReads { get; init; }

  /// <summary>
  /// The metadata for an instance that has read no shared vector field state: <see cref="MetadataJson(long)"/> with zero,
  /// which holds back the drop of every field turned off.
  /// </summary>
  /// <returns>The metadata as JSON text.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  public string MetadataJson() => MetadataJson(0);

  /// <summary>
  /// The metadata the heartbeat records for this instance, saying the strong-id document form this process writes
  /// (<see cref="MetadataJson(long, bool)"/>).
  /// </summary>
  /// <param name="sharedVectorFieldsObserved">The largest shared vector field state number this instance read in the
  /// store it beats in; zero, which holds back every drop, when it read none.</param>
  /// <returns>The metadata as JSON text.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  public string MetadataJson(long sharedVectorFieldsObserved) =>
    MetadataJson(sharedVectorFieldsObserved, Whizbang.Core.Perspectives.WhizbangIdDocumentForm.WritesUuidString);

  /// <summary>
  /// The metadata the heartbeat records for this instance: <see cref="Metadata"/>'s keys, with
  /// <see cref="STORED_FORM_LEVEL_KEY"/> set to <see cref="STORED_FORM_LEVEL"/> (#2323),
  /// <see cref="PARTITION_OWNERSHIP_LEVEL_KEY"/> set to <see cref="PARTITION_OWNERSHIP_LEVEL"/> (#2555),
  /// <see cref="STRONG_ID_DOCUMENT_LEVEL_KEY"/> set to <see cref="STRONG_ID_DOCUMENT_LEVEL"/> (#2518),
  /// <see cref="READ_CONTRACT_LEVEL_KEY"/> set to <see cref="READ_CONTRACT_LEVEL"/> (#2773),
  /// <see cref="STREAM_ORDER_LEVEL_KEY"/> set to <see cref="STREAM_ORDER_LEVEL"/> (#2994),
  /// <see cref="PERSPECTIVE_LIVES_LEVEL_KEY"/> set to <see cref="PERSPECTIVE_LIVES_LEVEL"/> (#3063),
  /// <see cref="COLLECTIVE_STAMPING_LEVEL_KEY"/> set to <see cref="COLLECTIVE_STAMPING_LEVEL"/> (#3028),
  /// <see cref="INTEGRITY_LEVEL_KEY"/> set to <see cref="Whizbang.Core.Addressing.IntegrityCapability.NONE"/> (#3087; the
  /// drivers pass their level through <see cref="MetadataJson(long, bool, int)"/>),
  /// <see cref="SHARED_VECTOR_FIELDS_OBSERVED_KEY"/> set to <paramref name="sharedVectorFieldsObserved"/> (#2631), and
  /// <see cref="STRONG_ID_DOCUMENT_FORM_KEY"/> when <paramref name="writesUuidStrings"/> (#2518): a driver whose store
  /// writes a strongly-typed id as its UUID string whatever the gate says (the Dapper driver) passes true. Every driver writes
  /// this, so no caller can leave the markers out or set them. Metadata that is not a JSON object is replaced by the
  /// markers alone.
  /// </summary>
  /// <param name="sharedVectorFieldsObserved">The largest shared vector field state number this instance read in the
  /// store it beats in; zero, which holds back every drop, when it read none.</param>
  /// <param name="writesUuidStrings">Whether this process writes strongly-typed ids as UUID strings.</param>
  /// <returns>The metadata as JSON text.</returns>
  /// <docs>data/event-store#trim-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStrongIdDocumentGateTests.cs:TheDapperHeartbeat_SaysItWritesTheUuidString_FromItsFirstBeatAsync</tests>
  public string MetadataJson(long sharedVectorFieldsObserved, bool writesUuidStrings) =>
    MetadataJson(sharedVectorFieldsObserved, writesUuidStrings, Whizbang.Core.Addressing.IntegrityCapability.NONE);

  /// <summary>
  /// The metadata the heartbeat records for this instance (<see cref="MetadataJson(long, bool)"/>), with
  /// <see cref="INTEGRITY_LEVEL_KEY"/> set to <paramref name="integrityLevel"/> as this release negotiates it (#3087). The
  /// driver passes the level its host registered (<see cref="Whizbang.Core.Addressing.IntegrityCapability.LevelOf"/>), so
  /// every beat it sends says it, whoever built the request; a caller's value for the key never survives.
  /// </summary>
  /// <param name="sharedVectorFieldsObserved">The largest shared vector field state number this instance read in the
  /// store it beats in; zero, which holds back every drop, when it read none.</param>
  /// <param name="writesUuidStrings">Whether this process writes strongly-typed ids as UUID strings.</param>
  /// <param name="integrityLevel">This instance's integrity capability level.</param>
  /// <returns>The metadata as JSON text.</returns>
  /// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:IntegrityLevel_IsTheLevelTheDriverPasses_NegotiatedAndNeverTheCallersAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:ThePostgresDriver_BeatsAtTheLevelItRegistered_AndRegistersTheReportStepAsync</tests>
  public string MetadataJson(long sharedVectorFieldsObserved, bool writesUuidStrings, int integrityLevel) {
    using var buffer = new System.IO.MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartObject();
      if (Metadata is { ValueKind: JsonValueKind.Object } given) {
        foreach (var property in given.EnumerateObject()
                   .Where(p => p.Name is not (STORED_FORM_LEVEL_KEY or PARTITION_OWNERSHIP_LEVEL_KEY
                     or STRONG_ID_DOCUMENT_LEVEL_KEY or SHARED_VECTOR_FIELDS_OBSERVED_KEY or STRONG_ID_DOCUMENT_FORM_KEY
                     or READ_CONTRACT_LEVEL_KEY or STREAM_ORDER_LEVEL_KEY or PERSPECTIVE_LIVES_LEVEL_KEY
                     or COLLECTIVE_STAMPING_LEVEL_KEY or INTEGRITY_LEVEL_KEY or PERSPECTIVE_READS_KEY))) {
          property.WriteTo(writer);
        }
      }
      writer.WriteNumber(STORED_FORM_LEVEL_KEY, STORED_FORM_LEVEL);
      writer.WriteNumber(PARTITION_OWNERSHIP_LEVEL_KEY, PARTITION_OWNERSHIP_LEVEL);
      writer.WriteNumber(STRONG_ID_DOCUMENT_LEVEL_KEY, STRONG_ID_DOCUMENT_LEVEL);
      writer.WriteNumber(READ_CONTRACT_LEVEL_KEY, READ_CONTRACT_LEVEL);
      writer.WriteNumber(STREAM_ORDER_LEVEL_KEY, STREAM_ORDER_LEVEL);
      writer.WriteNumber(PERSPECTIVE_LIVES_LEVEL_KEY, PERSPECTIVE_LIVES_LEVEL);
      writer.WriteNumber(COLLECTIVE_STAMPING_LEVEL_KEY, COLLECTIVE_STAMPING_LEVEL);
      writer.WriteNumber(INTEGRITY_LEVEL_KEY, Whizbang.Core.Addressing.IntegrityCapability.Negotiate(integrityLevel));
      writer.WriteNumber(SHARED_VECTOR_FIELDS_OBSERVED_KEY, sharedVectorFieldsObserved);
      if (PerspectiveReads is not null) {
        writer.WriteString(PERSPECTIVE_READS_KEY, PerspectiveReads);
      }
      if (writesUuidStrings) {
        writer.WriteString(STRONG_ID_DOCUMENT_FORM_KEY, STRONG_ID_DOCUMENT_FORM_UUID_STRING);
      }
      writer.WriteEndObject();
    }
    return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
  }
}
