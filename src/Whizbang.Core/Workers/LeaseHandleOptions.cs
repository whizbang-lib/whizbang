// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Configuration for <see cref="LeaseHandle"/> deadline behavior. Phase H step 9 slice 1.
/// </summary>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#lease-keeper</docs>
public sealed class LeaseHandleOptions {
  /// <summary>
  /// How many seconds before the SQL lease's <c>lease_expiry</c> the in-process token cancels.
  /// Default 30 s — gives the dispatch worker enough time to catch the cancellation, run the
  /// failure path, and release the lease BEFORE the DB-side expiry fires (which would otherwise
  /// race with <c>claim_orphaned_*</c> potentially re-issuing the same row).
  /// </summary>
  public int LeaseGraceSeconds { get; set; } = 30;

  /// <summary>
  /// Cap on how many times <see cref="LeaseHandle.TryExtendDeadline"/> can succeed before the
  /// handle refuses further extensions. Default 6. A lease is renewed once half of it is spent and each
  /// renewal moves the deadline one lease ahead, so a dispatch has (renewals + 2) half leases: at the
  /// default 5-minute lease, 6 renewals give about 20 minutes (up to about 25 when every renewal waits
  /// for the keeper's next pass) before the cap surfaces a hung handler: its token is canceled, the
  /// attempt fails, and the message is retried and eventually dead-lettered. A receptor that needs
  /// longer states its own maximum with <see cref="Whizbang.Core.Messaging.LongRunningAttribute"/>.
  /// </summary>
  public int MaxRenewalsPerWork { get; set; } = 6;
}
