// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Whizbang.Core.Startup;

/// <summary>One live instance, as the status surface's fleet section reports it.</summary>
/// <param name="InstanceId">The instance's id — the key that finds the responder's own row.</param>
/// <param name="ServiceName">The service the instance belongs to.</param>
/// <param name="HostName">Where it runs.</param>
/// <param name="LastHeartbeatAt">
/// When it was last heard from. Every fleet row is only as current as this — a reader must judge
/// freshness per row, or an instance that died thirty seconds ago reads as healthy.
/// </param>
/// <param name="Capabilities">
/// What the instance currently holds, from the recorded holdings — "which instance is the migrator
/// right now" as a join, not a fan-out. Derived state: the lock decides, the row reports.
/// </param>
/// <docs>operations/startup/startup-status</docs>
/// <param name="LifecyclePhase">The phase the instance last recorded for itself, when it has.</param>
/// <param name="LibraryVersion">The library version its binary runs, when recorded — during a
/// mixed-version rollout this is the first question anyone asks.</param>
/// <param name="Evicted">Whether the instance is tombstoned — refused at heartbeat, capability
/// acquisition and claims. An evicted peer no longer counts for anything, handshakes included.</param>
/// <param name="IsLive">Whether the database's one liveness rule (#2027, <c>wh_instance_is_live</c>) calls the
/// instance live; it counts an instance holding its alive-lock between slow beats. Nothing reading the fleet judges
/// liveness from <paramref name="LastHeartbeatAt"/>, which is for display.</param>
public sealed record FleetInstanceStatus(
  Guid InstanceId, string ServiceName, string HostName, DateTimeOffset LastHeartbeatAt,
  IReadOnlyList<string> Capabilities, string? LifecyclePhase = null, string? LibraryVersion = null,
  bool Evicted = false, bool IsLive = false) {
  /// <summary>
  /// What the instance has been given to do (#2595), from the database's one derived assignment; null when the database
  /// cannot answer yet (a fleet read during a cold boot, before this release's migration created the function).
  /// </summary>
  /// <docs>operations/startup/startup-status#instance-assignments</docs>
  public InstanceAssignmentKind? Assignment { get; init; }

  /// <summary>How many of the partitions the instance owns (#2595); null when <see cref="Assignment"/> is.</summary>
  /// <docs>operations/startup/startup-status#instance-assignments</docs>
  public int? OwnedPartitions { get; init; }

  /// <summary>
  /// The integrity capability level the instance announces in its heartbeat (#3087,
  /// <see cref="Whizbang.Core.Messaging.HeartbeatRequest.INTEGRITY_LEVEL_KEY"/>); null when it announced none (a release
  /// before it), which its peers read as <see cref="Whizbang.Core.Addressing.IntegrityCapability.NONE"/>.
  /// </summary>
  /// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:TheFleet_ShowsEachInstancesIntegrityLevel_AndNoneForOneThatAnnouncedNoneAsync</tests>
  public int? IntegrityLevel { get; init; }
}

/// <summary>
/// The fleet section of a status response: either the live instances from the database, or an
/// honest statement of why they cannot be seen. Never an empty list standing in for "unreachable" —
/// "no other instances" and "cannot see the other instances" mean opposite things during an incident.
/// </summary>
/// <param name="Available">Whether the fleet could be read.</param>
/// <param name="UnavailableReason">Why not, when it could not.</param>
/// <param name="Instances">The live instances, when it could.</param>
/// <docs>operations/startup/startup-status</docs>
public sealed record FleetStatusReport(
  bool Available, string? UnavailableReason, IReadOnlyList<FleetInstanceStatus> Instances) {

  /// <summary>An unavailable fleet with the stated reason.</summary>
  public static FleetStatusReport Unavailable(string reason) => new(false, reason, []);
}

/// <summary>
/// Reads the fleet for the status surface. Supplied by the storage driver — the fleet lives in the
/// database, and only a driver knows how to reach it. When none is registered, the surface reports
/// the fleet section unavailable with that as the reason, which is the honest answer.
/// </summary>
/// <docs>operations/startup/startup-status</docs>
public interface IStartupFleetStatusSource {
  /// <summary>Reads the live instances. Implementations should throw on failure — the surface
  /// translates the failure into an unavailable fleet section rather than an error response.</summary>
  Task<IReadOnlyList<FleetInstanceStatus>> GetFleetAsync(CancellationToken cancellationToken);
}
