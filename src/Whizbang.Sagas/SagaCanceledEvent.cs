// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// A caller canceled a saga run: published once, on the run's own stream, under the run's finality claim, so it is the
/// run's ending exactly when no completion won first.
/// </summary>
/// <remarks>
/// Apply it in the saga projection with <c>SagaApplyHelper.TrackCanceled</c>. The rollback is signaled at once
/// (<see cref="SagaRolledBackEvent"/> with <c>FinalStatus = Canceled</c>), and the run's books close
/// (<see cref="SagaClosedEvent"/>) once its in-flight items are quiet.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:CanceledEvent_RoundTripsThroughTheFrameworkContextAsync</tests>
[PinnedId("157619bb-a579-40aa-9736-8cbb7d6340ed")]
public class SagaCanceledEvent : SagaEventBase, ISagaEvent {

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>The run's entity id: the business entity the saga was initiated for.</summary>
  public Guid EntityId { get; set; }

  /// <summary>The run's stream id; the event is stored on that stream.</summary>
  [StreamId]
  public Guid StreamId { get; set; }

  /// <summary>Why the caller canceled the run.</summary>
  public string Reason { get; set; } = string.Empty;

  /// <summary>When the cancel was asked for.</summary>
  public DateTimeOffset RequestedAt { get; set; }
}
