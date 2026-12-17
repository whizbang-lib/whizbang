// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Marker interface that opts a perspective model into <b>strict cross-pod ordering</b> at the
/// storage UPSERT layer.
/// </summary>
/// <remarks>
/// <para>
/// By default, the Postgres atomic UPSERT path is permissive: when an incoming write carries a
/// null <c>metadata.CommitSequence</c> the row is overwritten unconditionally
/// (last-writer-wins). That is a deliberate contract — see
/// <c>CrossPodStaleReadRegressionRaceTests</c> — so the storage layer can trust the
/// <c>PerspectiveWorker</c> stream-affinity gate (v0.740) to serialize writes upstream.
/// </para>
/// <para>
/// Per-item saga streams (<see cref="Whizbang.Sagas.Models.SagaItemModel"/>) ship
/// <c>CommitSequence=null</c> by design (the stamper doesn't cover the per-item fan-out path)
/// and saw a production cross-pod lost-update strand survive even with the stream-affinity
/// gate (a small fraction of per-item rows in a saga reverted to
/// <c>State=Running</c> after their <c>SagaItemCompletedEvent</c> was durable). The reconciler
/// healed the saga but the projection drift persisted on the row.
/// </para>
/// <para>
/// Models that implement this marker get a stricter UPSERT <c>WHERE</c> clause: the row is
/// updated only when the incoming event sits at or after the row's own event in the stream (#3153):
/// by the version the event store holds each at, when both are events of one stream, which is the
/// order the stream was written in and the order its live apply folds it in. Writes of an event the
/// stream holds before the row's are dropped. Where the two are not events of one stream, the commit
/// sequence orders them, and an absent one on either side is no opinion. The event id is never read
/// as a position: an id is minted by whoever produced the event, and an event derived from an older
/// cause carries an id that sorts before events stored ahead of it.
/// </para>
/// <para>
/// A write AT the stored position lands (#1608). A rewind or a rebuild re-folds the stream and records its
/// last event, which is the event the row already holds whenever a late event sits below the newest one; refusing
/// that write refused the correction, and the late event was reported applied while the row never received it. A
/// redelivery of the row's own event never reaches the store (the runner's idempotency filter drops it), and a
/// live fold of a late event that the guard refuses is re-folded by a rewind instead of being reported applied.
/// </para>
/// <para>
/// A rebuild's write takes the commit-sequence guard instead (#1819), as every other model's rebuild does: it
/// re-derived the row from every event, so whether the row moved past its last event is no question for it. A stale
/// read is still refused on the row version.
/// </para>
/// <para>
/// This is opt-in because the strict comparison is more restrictive than the legacy contract.
/// Models that have already adopted the framework's stamper-lag forwarding pattern keep working
/// unchanged; only models that explicitly want strand prevention beyond the stream-affinity
/// gate need the marker.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/versioned-apply</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:StaleEventWrite_OnVersionedTarget_DoesNotRegressTerminalRowAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:NewerEventWrite_OnVersionedTarget_AdvancesRowAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:WriteAtTheStoredEventId_OnVersionedTarget_LandsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:LiveWriteOfALaterStreamEventWithAnOlderId_OnVersionedTarget_LandsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedApplyTargetTests.cs:LiveWriteOfAnEarlierStreamEvent_OnVersionedTarget_IsRefusedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLateEventApplyTests.cs:TheLaterEventCommitsFirst_EveryRowStillHoldsBothEventsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionedRebuildOrderingTests.cs:RebuildStreamsAsync_VersionedModelWithEventsAppendedOutOfIdOrder_WritesTheFoldedRowAsync</tests>
public interface IVersionedApplyTarget;
