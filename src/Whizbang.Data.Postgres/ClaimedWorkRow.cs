// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel.DataAnnotations.Schema;

namespace Whizbang.Data.Postgres;

/// <summary>
/// One row of a claim's answer (<c>claim_work</c>), as both PostgreSQL drivers read it (<see cref="ClaimWorkCall"/>).
/// Matches the function's return type structure.
/// </summary>
internal sealed class ClaimedWorkRow {
  /// <summary>150: the inbox row's effective priority; null for other sources.</summary>
  [Column("priority")]
  public int? Priority { get; set; }

  /// <summary>150: the inbox row's arrival; null for other sources.</summary>
  [Column("received_at")]
  public DateTimeOffset? ReceivedAt { get; set; }

  [Column("instance_rank")]
  public int? InstanceRank { get; set; }

  [Column("active_instance_count")]
  public int? ActiveInstanceCount { get; set; }

  [Column("source")]
  public required string Source { get; set; }  // 'outbox', 'inbox', 'receptor', 'perspective'

  [Column("work_id")]
  public Guid? WorkId { get; set; }  // message_id or event_work_id or processing_id (NULL for stream-only perspective rows)

  [Column("work_stream_id")]
  public Guid? StreamId { get; set; }

  [Column("partition_number")]
  public int? PartitionNumber { get; set; }  // Partition assignment for load balancing

  [Column("destination")]
  public string? Destination { get; set; }  // Topic name (outbox) or handler name (inbox)

  [Column("message_type")]
  public string? MessageType { get; set; }  // For outbox/inbox

  [Column("envelope_type")]
  public string? EnvelopeType { get; set; }  // For outbox work only

  [Column("message_data")]
  public string? MessageData { get; set; }

  [Column("metadata")]
  public string? Metadata { get; set; }  // JSONB as string

  [Column("status")]
  public int? Status { get; set; }  // MessageProcessingStatus flags (NULL for stream-only perspective rows)

  [Column("attempts")]
  public int? Attempts { get; set; }

  [Column("is_newly_stored")]
  public bool? IsNewlyStored { get; set; }

  [Column("is_orphaned")]
  public bool? IsOrphaned { get; set; }

  [Column("error")]
  public string? Error { get; set; }  // Error message (NULL if no error)

  [Column("failure_reason")]
  public int? FailureReason { get; set; }  // MessageFailureReason enum value (NULL if no failure)

  [Column("perspective_name")]
  public string? PerspectiveName { get; set; }  // NULL for non-perspective work

  /// <summary>570 (#2556): the epoch this instance held the row's partition at when it claimed it; null off map mode.</summary>
  public long? PartitionEpoch { get; set; }

  /// <summary>570 (#2556): the partition the epoch is of: the row's, or its stream's when the row names none.</summary>
  public int? TenurePartition { get; set; }
}
