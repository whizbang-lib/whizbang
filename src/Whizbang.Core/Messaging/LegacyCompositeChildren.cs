// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// A store's legacy composite children (#3184): the children of composites a receiver held under the ids it derived before
/// #2266, by state, and the operator's step that clears the duplicates among them now instead of after days of re-asks.
/// </summary>
/// <remarks>
/// <para>
/// Each legacy child is in one <see cref="LegacyCompositeChildState"/>, and only one state needs work:
/// <see cref="LegacyCompositeChildState.Placed"/> children are corrected by design and never re-keyed;
/// <see cref="LegacyCompositeChildState.Excluded"/> ones are settled; <see cref="LegacyCompositeChildState.EligibleDuplicate"/>
/// ones are duplicates the #2818 rule excludes once the origin has answered them unknown three times, which
/// <see cref="ClearDuplicatesAsync"/> excludes now; <see cref="LegacyCompositeChildState.AwaitingOperator"/> ones were
/// escalated to an operator, and no answer from the origin will change them; <see cref="LegacyCompositeChildState.Waiting"/>
/// ones will be asked of the origin again (<see cref="LegacyCompositeChildCount.NextAskAt"/> says when).
/// </para>
/// <para>
/// The cleanup goes through <see cref="IIntegrityExclusions"/> with the selection kind
/// <see cref="IntegrityUnresolvedKinds.LegacyDuplicates"/>, so each exclusion is queued, applied in bounded batches by the
/// maintenance step, logged in the audit log, and reversed by its request id
/// (<see cref="IntegrityUnexclusionRequest.RequestId"/>). The duplicates it picks are exactly what the rule would exclude:
/// both read one predicate.
/// </para>
/// </remarks>
/// <docs>resilience/legacy-composite-children</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.cs</tests>
public interface ILegacyCompositeChildren {
  /// <summary>
  /// The store's legacy composite children by state, per origin, tenant and type, with a count and a sample of ids. Read
  /// only, and bounded by <see cref="LegacyCompositeChildOptions.MaxRowsRead"/> rows of each source per origin, so it is safe to run on
  /// a busy store. The integrity health report states its eligible duplicates too: each maintenance cycle runs it for each origin and
  /// records, per origin, the count an operator can clear now as the health fact
  /// <see cref="Observability.IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES"/>, which the report, its gauge and its
  /// log read. The waiting children are no health fact (waiting is their normal state between the origin's daily re-asks,
  /// with nothing for an operator to do); their count is available here and through <c>wh_legacy_composite_children</c>.
  /// #3244: the children awaiting an operator are a health fact per origin
  /// (<see cref="Observability.IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR"/>), and a read that stopped at its bound
  /// is one too (<see cref="Observability.IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED"/>, per origin since #3267). Only
  /// what integrity counts is read: an audit event or any other event no fold compares is none. #3267: an event is a legacy
  /// child only by a composite's structure as well as its id's time; one without it is
  /// <see cref="LegacyCompositeChildState.UnknownToOrigin"/> once the origin answered it unknown.
  /// </summary>
  /// <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
  /// <param name="originServiceId">One origin, or null for every origin.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The counts, and whether a read stopped at its bound.</returns>
  Task<LegacyCompositeChildReport> IdentifyAsync(Guid? originServiceId = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Clears the legacy duplicates eligible for exclusion now. Report-only unless <see cref="LegacyDuplicateCleanupRequest.Apply"/>:
  /// it then queues an integrity exclusion of them, applied by the maintenance step in bounded batches.
  /// </summary>
  /// <param name="request">Who asks, why, which origin, and whether to apply.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What would be (or was queued to be) excluded, per origin, and the request id that reverses it.</returns>
  /// <exception cref="ArgumentException">No reason, nobody named, or this service named as the origin.</exception>
  Task<LegacyDuplicateCleanupResult> ClearDuplicatesAsync(LegacyDuplicateCleanupRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Where a legacy composite child stands, and what it needs (#3184).</summary>
/// <docs>resilience/legacy-composite-children#which-kind-needs-what</docs>
public enum LegacyCompositeChildState {
  /// <summary>
  /// Placed by correspondence, with the origin's id recorded: every integrity fold corrects it from its legacy id to the
  /// origin's, by design. It is never re-keyed, because dedup, the perspectives and the archive know it by its stored id.
  /// Nothing to do.
  /// </summary>
  Placed,

  /// <summary>Excluded from integrity, by the #2818 rule or an operator: a duplicate the origin never stored, settled.</summary>
  Excluded,

  /// <summary>
  /// Held without a position, and its stream holds the origin's copy: a duplicate the #2818 rule excludes after its
  /// re-asks, which the operator's cleanup excludes now.
  /// </summary>
  EligibleDuplicate,

  /// <summary>
  /// Held without a position, with no copy beside it, not escalated: the origin will be asked about it again, at
  /// <see cref="LegacyCompositeChildCount.NextAskAt"/> at the earliest.
  /// </summary>
  Waiting,

  /// <summary>
  /// Held without a position, with no copy beside it, and escalated to an operator (#3244): the origin answered it unknown
  /// to the bound, and no further answer will change it. An operator excludes it, or repairs what it stands for.
  /// </summary>
  AwaitingOperator,

  /// <summary>
  /// Not a legacy composite child (#3267): held without a position under an id embedded before the legacy boundary, but with
  /// no composite's structure (no other event held or archived under its composite prefix, and a first hop naming no
  /// composite), and the origin answered it unknown. An event of a stream the origin purged before it kept positions, or a
  /// lone event: reported apart so an operator does not look for composite children that do not exist. Escalated ones
  /// count among the held events awaiting an operator (<c>origin_positions_awaiting_operator</c>), never as legacy children.
  /// </summary>
  UnknownToOrigin,
}

/// <summary>How many legacy composite children of one origin, tenant and type are in one state (#3184).</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="TenantScope">The tenant scope; empty for an unscoped event.</param>
/// <param name="EventType">The stored type name.</param>
/// <param name="State">The state.</param>
/// <param name="Count">How many.</param>
/// <param name="SampleEventIds">The first ids of the group, at most <see cref="LegacyCompositeChildOptions.SampleSize"/>.</param>
/// <docs>resilience/legacy-composite-children#identifying-them</docs>
public sealed record LegacyCompositeChildCount(
  Guid OriginServiceId, string TenantScope, string EventType, LegacyCompositeChildState State, long Count,
  IReadOnlyList<Guid> SampleEventIds) {
  /// <summary>
  /// For a <see cref="LegacyCompositeChildState.Waiting"/> group, when the origin is next asked about one of its children it
  /// answered unknown, by the position fill's own backoff (#3244); null when none was answered unknown yet (each is asked on
  /// the fill's next lap) and for every other state. A time already past means the next fill cycle asks it.
  /// </summary>
  public DateTimeOffset? NextAskAt { get; init; }
}

/// <summary>A store's legacy composite children by state (#3184).</summary>
/// <docs>resilience/legacy-composite-children#identifying-them</docs>
public sealed record LegacyCompositeChildReport {
  /// <summary>Per origin, tenant, type and state.</summary>
  public IReadOnlyList<LegacyCompositeChildCount> Counts { get; init => field = value ?? []; } = [];

  /// <summary>True when a read stopped at <see cref="LegacyCompositeChildOptions.MaxRowsRead"/>: the counts are floors.</summary>
  public bool Truncated { get; init; }

  /// <summary>
  /// #3267: the origins whose own read stopped at <see cref="LegacyCompositeChildOptions.MaxRowsRead"/>, each read to a bound
  /// of its own: their counts are floors, and every other origin's are complete.
  /// </summary>
  public IReadOnlyList<Guid> TruncatedOrigins { get; init => field = value ?? []; } = [];

  /// <summary>How many children are in <paramref name="state"/>, over every origin, tenant and type.</summary>
  /// <param name="state">The state.</param>
  /// <returns>The total.</returns>
  public long CountOf(LegacyCompositeChildState state) => Counts.Where(c => c.State == state).Sum(c => c.Count);
}

/// <summary>A request to clear the legacy duplicates eligible for exclusion now (#3184). Report-only by default.</summary>
/// <docs>resilience/legacy-composite-children#clearing-the-duplicates</docs>
public sealed record LegacyDuplicateCleanupRequest {
  /// <summary>The reason recorded on each exclusion unless another is given.</summary>
  public const string DEFAULT_REASON =
    "A legacy composite child whose stream holds the origin's copy of it, excluded now rather than after the #2818 rule's re-asks (#3184)";

  /// <summary>Who asked: required, recorded on every exclusion and in the audit log.</summary>
  public required string RequestedBy { get; init; }

  /// <summary>Why: recorded on every exclusion and in the audit log.</summary>
  public string Reason { get; init; } = DEFAULT_REASON;

  /// <summary>Only this origin's duplicates; null for every origin.</summary>
  public Guid? OriginServiceId { get; init; }

  /// <summary>Exclude them; false (the default) reports what would be excluded and changes nothing.</summary>
  public bool Apply { get; init; }
}

/// <summary>What a legacy duplicate cleanup did, or would do (#3184).</summary>
/// <docs>resilience/legacy-composite-children#clearing-the-duplicates</docs>
public sealed record LegacyDuplicateCleanupResult {
  /// <summary>True when the exclusion was queued; false for a report.</summary>
  public bool Applied { get; init; }

  /// <summary>The queued exclusion request: pass it to <see cref="IntegrityUnexclusionRequest.RequestId"/> to reverse it.</summary>
  public Guid? RequestId { get; init; }

  /// <summary>For a report, true when the count stopped at the dry run's cap.</summary>
  public bool Capped { get; init; }

  /// <summary>For a report, per origin and outcome, how many duplicates (<c>marked</c>: would be excluded).</summary>
  public IReadOnlyList<IntegrityExclusionOutcome> Outcomes { get; init => field = value ?? []; } = [];
}

/// <summary>Identifying legacy composite children (<c>Whizbang:StreamIntegrity:LegacyCompositeChildren</c>, #3184).</summary>
/// <docs>resilience/legacy-composite-children#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildOptionsTests.cs</tests>
public sealed class LegacyCompositeChildOptions {
  /// <summary>The most sample ids a group may name.</summary>
  public const int MAX_SAMPLE_SIZE = 100;

  /// <summary>
  /// The most rows one identification reads of each of its sources for each origin (<c>...:LegacyCompositeChildren:MaxRowsRead</c>,
  /// default 10,000; per origin since #3267, so one origin's rows never hide another's). At least 1.
  /// </summary>
  public int MaxRowsRead { get; set; } = 10_000;

  /// <summary>
  /// The ids named per group (<c>...:LegacyCompositeChildren:SampleSize</c>, default 5). From 0 to
  /// <see cref="MAX_SAMPLE_SIZE"/>.
  /// </summary>
  public int SampleSize { get; set; } = 5;
}
