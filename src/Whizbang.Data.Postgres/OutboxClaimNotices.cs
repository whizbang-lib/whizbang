// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>Notices <c>claim_work</c> raises for the coordinator to act on, read by both PostgreSQL drivers' claim (<see cref="ClaimWorkCall"/>).</summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
internal static class OutboxClaimNotices {
  /// <summary>Raised when the outbox acquisition leased its whole row bound (171).</summary>
  internal const string ACQUISITION_FULL = "whizbang.outbox_acquisition_full=true";

  /// <summary>Raised when the calling instance's registration row is missing or stale (196).</summary>
  internal const string REGISTRATION_STALE = "whizbang.instance_registration_stale=true";

  /// <summary>203 (#1254): the claim was handed a partition assignment version that is no longer published or leased.</summary>
  internal const string PARTITION_ASSIGNMENT_STALE = "whizbang.partition_assignment_stale=true";
}
