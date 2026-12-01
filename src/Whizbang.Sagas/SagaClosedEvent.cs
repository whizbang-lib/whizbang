// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>The closing event of a saga run.</summary>
[PinnedId("6c1f0e9a-4b7d-4e2a-9f35-8d0b2c7e5a41")]
public class SagaClosedEvent : SagaEventBase, ISagaEvent {
  /// <inheritdoc />
  public string SagaName { get; set; } = string.Empty;

  /// <inheritdoc />
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>How the run ended.</summary>
  public SagaStatus FinalStatus { get; set; }

  /// <summary>The run's outcome, if it signaled one.</summary>
  public SagaOutcome? Outcome { get; set; }

  /// <summary>Why the run ended as it did.</summary>
  public string Reason { get; set; } = string.Empty;

  /// <summary>When the run was initiated.</summary>
  public DateTimeOffset? InitiatedAt { get; set; }

  /// <summary>When the run's ending was decided.</summary>
  public DateTimeOffset FinalAt { get; set; }

  /// <summary>When the books closed.</summary>
  public DateTimeOffset ClosedAt { get; set; }

  /// <summary>The run's item count.</summary>
  public int TotalItems { get; set; }

  /// <summary>Items completed.</summary>
  public int CompletedItems { get; set; }

  /// <summary>Items failed.</summary>
  public int FailedItems { get; set; }

  /// <summary>Items never started.</summary>
  public int NotStartedItems { get; set; }

  /// <summary>The failed items.</summary>
  public IReadOnlyList<SagaClosedItemFailure> Failures { get; set; } = [];

  /// <summary>Failed items not listed.</summary>
  public int FailuresOmitted { get; set; }
}

/// <summary>One failed item.</summary>
/// <param name="ItemIdentifier">The item.</param>
/// <param name="ErrorMessage">Its error.</param>
public sealed record SagaClosedItemFailure(string ItemIdentifier, string? ErrorMessage);
