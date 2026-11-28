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
  /// The stored form level this build reads: 1 reads stored metadata that leaves out the message id and hop scope its row
  /// holds (#2323); 2 also reads event bodies whose vectors are stored packed binary32 (#2625). Monotonic: a later stored
  /// form raises it, never this one, and each level reads every form a lower level reads.
  /// </summary>
  /// <docs>data/event-store#trim-gate</docs>
  /// <docs>data/event-store#packing-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs:StoredFormLevel_IsTwo_TheLevelThatReadsTrimmedRowsAndPackedVectorsAsync</tests>
  public const int STORED_FORM_LEVEL = 2;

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
  /// The metadata key of the largest shared vector field state number this instance has read (#2631,
  /// <see cref="Whizbang.Core.Perspectives.SharedVectorFields.ObservedSequence"/>, which the driver passes to
  /// <see cref="MetadataJson(long)"/> for the store it beats in): a field turned off has its read view
  /// and vector table dropped only once every live instance reports at least the number of the state that settled it.
  /// </summary>
  /// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SharedVectorFieldsTests.cs:TheHeartbeat_ReportsTheNumberItIsGiven_InPlaceOfTheCallersOwnAsync</tests>
  public const string SHARED_VECTOR_FIELDS_OBSERVED_KEY = "shared_vector_fields_observed";

  /// <summary>
  /// The metadata for an instance that has read no shared vector field state: <see cref="MetadataJson(long)"/> with zero,
  /// which holds back the drop of every field turned off.
  /// </summary>
  /// <returns>The metadata as JSON text.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  public string MetadataJson() => MetadataJson(0);

  /// <summary>
  /// The metadata the heartbeat records for this instance: <see cref="Metadata"/>'s keys, with
  /// <see cref="STORED_FORM_LEVEL_KEY"/> set to <see cref="STORED_FORM_LEVEL"/> (#2323) and
  /// <see cref="PARTITION_OWNERSHIP_LEVEL_KEY"/> set to <see cref="PARTITION_OWNERSHIP_LEVEL"/> (#2555). Every driver writes this, so no
  /// caller can leave the marker out. Metadata that is not a JSON object is replaced by the marker alone.
  /// <see cref="SHARED_VECTOR_FIELDS_OBSERVED_KEY"/> is set to <paramref name="sharedVectorFieldsObserved"/> (#2631).
  /// </summary>
  /// <param name="sharedVectorFieldsObserved">The largest shared vector field state number this instance read in the
  /// store it beats in; zero, which holds back every drop, when it read none.</param>
  /// <returns>The metadata as JSON text.</returns>
  /// <docs>data/event-store#trim-gate</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeartbeatRequestStoredFormLevelTests.cs</tests>
  public string MetadataJson(long sharedVectorFieldsObserved) {
    using var buffer = new System.IO.MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartObject();
      if (Metadata is { ValueKind: JsonValueKind.Object } given) {
        foreach (var property in given.EnumerateObject()
                   .Where(p => p.Name is not (STORED_FORM_LEVEL_KEY or PARTITION_OWNERSHIP_LEVEL_KEY or SHARED_VECTOR_FIELDS_OBSERVED_KEY))) {
          property.WriteTo(writer);
        }
      }
      writer.WriteNumber(STORED_FORM_LEVEL_KEY, STORED_FORM_LEVEL);
      writer.WriteNumber(PARTITION_OWNERSHIP_LEVEL_KEY, PARTITION_OWNERSHIP_LEVEL);
      writer.WriteNumber(SHARED_VECTOR_FIELDS_OBSERVED_KEY, sharedVectorFieldsObserved);
      writer.WriteEndObject();
    }
    return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
  }
}
