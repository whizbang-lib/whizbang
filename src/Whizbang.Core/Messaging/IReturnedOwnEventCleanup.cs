// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The operator's step for this service's own events stored before the receive boundary refused them (#3246): events of
/// a type this service owns (<see cref="ReturnedOwnEvents"/>) held as received from another service, which a consumer
/// delivered back under its own name. The receive boundary now refuses them; the ones already stored stay in the sender's
/// lane here, a second copy of this service's history that every comparison with the sender counts, until this clears
/// them.
/// </summary>
/// <remarks>
/// <para>
/// The cleanup goes through <see cref="IIntegrityExclusions"/>, selecting the received events of this service's own stored
/// types, so each exclusion is queued, applied in bounded batches by the maintenance step, logged in the audit log, and
/// reversed by its request id (<see cref="IntegrityUnexclusionRequest.RequestId"/>). Nothing is deleted: the rows leave
/// every integrity comparison, and this service's own lane is not touched, because a returned copy can be a duplicate of
/// an event that lane already holds under another id (a composite's child under a consumer's derived id).
/// </para>
/// <para>
/// Report-only unless asked to apply, like every operator step on integrity. Never run by the framework itself: whether a
/// store's history is drawn a line under is an operator's call (the exclusion is an escape hatch, never a repair).
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReturnedOwnEventCleanupApiTests.cs</tests>
public interface IReturnedOwnEventCleanup {
  /// <summary>
  /// Reports this service's own events stored as received from another service, per origin; asked to apply, queues an
  /// integrity exclusion of them.
  /// </summary>
  /// <param name="request">Who asks, why, which origin, and whether to apply.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The own types it selected, what would be (or was queued to be) excluded per origin, and the request id that
  /// reverses it.</returns>
  /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
  /// <exception cref="ArgumentException">No reason, nobody named, or this service named as the origin.</exception>
  Task<ReturnedOwnEventCleanupResult> ClearAsync(ReturnedOwnEventCleanupRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A request to clear this service's own events stored as received from another service (#3246).</summary>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
public sealed record ReturnedOwnEventCleanupRequest {
  /// <summary>The reason recorded on each exclusion unless another is given.</summary>
  public const string DEFAULT_REASON =
    "An event of a type this service owns, stored as received from another service that delivered it back (#3246)";

  /// <summary>Who asked: required, recorded on every exclusion and in the audit log.</summary>
  public required string RequestedBy { get; init; }

  /// <summary>Why: recorded on every exclusion and in the audit log.</summary>
  public string Reason { get; init; } = DEFAULT_REASON;

  /// <summary>Only the events received from this origin; null for every origin.</summary>
  public Guid? OriginServiceId { get; init; }

  /// <summary>Exclude them; false (the default) reports what would be excluded and changes nothing.</summary>
  public bool Apply { get; init; }
}

/// <summary>What a cleanup of returned own events did, or would do (#3246).</summary>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
public sealed record ReturnedOwnEventCleanupResult {
  /// <summary>
  /// The stored type names this service owns, the ones the cleanup selected by. Empty when this service owns no domain or
  /// stores none of its own types; nothing is then selected, reported or queued.
  /// </summary>
  public IReadOnlyList<string> OwnTypes { get; init; } = [];

  /// <summary>True when the exclusion was queued; false for a report, or when there was nothing to select by.</summary>
  public bool Applied { get; init; }

  /// <summary>The queued exclusion request: pass it to <see cref="IntegrityUnexclusionRequest.RequestId"/> to reverse it.</summary>
  public Guid? RequestId { get; init; }

  /// <summary>For a report, true when the count stopped at the dry run's cap.</summary>
  public bool Capped { get; init; }

  /// <summary>For a report, per origin and outcome, how many events (<c>marked</c>: would be excluded).</summary>
  public IReadOnlyList<IntegrityExclusionOutcome> Outcomes { get; init; } = [];
}
