// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// The answer to a <see cref="CancelSagaCommand"/> the owning service accepted: the run will not commit, now, and closes
/// once its in-flight items are quiet.
/// </summary>
/// <remarks>
/// Ephemeral: it is an answer, not part of any run's history. It is written on a stream of its own, derived from the
/// run, never on the run's stream, whose lifecycle facts are Sourced. A sender that needs to wait for closure waits on
/// <see cref="SagaClosedEvent"/>, never on a delay.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_AcceptedRun_RespondsAcceptedAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:CancelCommandTypes_RoundTripThroughTheFrameworkContextAsync</tests>
[PinnedId("41617afe-5ab2-4385-bdc3-84d98a30c7f0")]
public sealed record SagaCancelAccepted : IEphemeralEvent {

  /// <summary>The namespace the answer's stream id is derived under.</summary>
  private static readonly Guid _streamNamespace = Guid.Parse("e5045a70-b9ae-447d-8b8f-c4b6b7b74e89");

  /// <summary>The saga the run belongs to.</summary>
  public required string SagaName { get; init; }

  /// <summary>The canceled run's stream id.</summary>
  public required Guid SagaId { get; init; }

  /// <summary><see cref="SagaCancelStatus.Canceled"/> when this cancel decided the run, <see cref="SagaCancelStatus.AlreadyCanceled"/> when an earlier one had.</summary>
  public required SagaCancelStatus Status { get; init; }

  /// <summary>Whether the run's books were already closed.</summary>
  public required bool IsClosed { get; init; }

  /// <summary>The answer's own stream: derived from the run, and never the run's stream.</summary>
  [StreamId]
  public Guid StreamId { get; init; }

  /// <summary>The stream an answer about <paramref name="sagaId"/> is written on.</summary>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>A stream id derived from the run's, the same for every answer about it.</returns>
  public static Guid StreamOf(Guid sagaId) => SagaItemStreams.Of(_streamNamespace, sagaId, "cancel-accepted");
}
