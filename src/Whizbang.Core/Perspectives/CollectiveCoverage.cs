// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// What a collective apply does with a soft-deleted record of its model (#3028 addendum A.1). A live record is always
/// applied; this says what happens to a record whose stream's last life was deleted.
/// </summary>
/// <remarks>
/// <c>Inherit</c> takes the next layer: per apply, then the handler's <see cref="CollectiveApplyForAttribute"/>, then
/// <see cref="CollectiveDefaults"/>. The resolved value is recorded on the apply, and every replay uses the recorded value.
/// Phase 0 of #3028 declares the type for the convergence scenarios; the apply does not honor it yet.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
public enum SoftDeletedRowTreatment {
  /// <summary>Take the next layer's value.</summary>
  Inherit = 0,

  /// <summary>Update the deleted record in place, now. The built-in default.</summary>
  Apply = 1,

  /// <summary>Hold the apply back for the record and fold it after the record's undelete event.</summary>
  Defer = 2,

  /// <summary>Never apply it to the record, not even after an undelete.</summary>
  Skip = 3,
}

/// <summary>
/// What a collective apply does with a record that is out of its table when the apply passes it: archived with its stream,
/// or evicted by row retention (#3028 addendum A.1). Updating it in place is not possible, so there is no <c>Apply</c>.
/// </summary>
/// <remarks>The values match <see cref="SoftDeletedRowTreatment"/> on purpose.</remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
public enum AbsentRowTreatment {
  /// <summary>Take the next layer's value.</summary>
  Inherit = 0,

  /// <summary>Fold the apply when the record returns, at the point it left. The built-in default.</summary>
  Defer = 2,

  /// <summary>Never apply it to the record, not even after it returns.</summary>
  Skip = 3,
}

/// <summary>
/// The consumer's norm for every collective apply (#3028 addendum A.3): set once, at registration or from
/// <c>Whizbang:Collectives</c>, and inherited by every apply that does not say otherwise.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed class CollectiveDefaults {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:Collectives";

  /// <summary>What an apply does with a soft-deleted record. Default <see cref="SoftDeletedRowTreatment.Apply"/>.</summary>
  public SoftDeletedRowTreatment SoftDeletedRows { get; set; } = SoftDeletedRowTreatment.Apply;

  /// <summary>What an apply does with a record archived with its stream. Default <see cref="AbsentRowTreatment.Defer"/>.</summary>
  public AbsentRowTreatment ArchivedRows { get; set; } = AbsentRowTreatment.Defer;

  /// <summary>What an apply does with a record evicted by row retention. Default <see cref="AbsentRowTreatment.Defer"/>.</summary>
  public AbsentRowTreatment EvictedRows { get; set; } = AbsentRowTreatment.Defer;

  /// <summary>How many pending applies one catch-up rewind folds before it commits and continues. Default 512.</summary>
  public int MaxCatchUpAppliesPerRewind { get; set; } = 512;
}

/// <summary>
/// The spec a <c>[CollectiveApplyFor]</c> handler returns (#3028 addendum A.2): the setters, the optional cohort predicate,
/// and the options this one apply takes where it differs from the handler's and the consumer's.
/// </summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <param name="Setters">The setters the apply runs on every record it reaches.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveSpec<TModel>(Expression<Action<ICollectiveSetters<TModel>>> Setters)
    : ICollectiveSpec<TModel> where TModel : class {
  /// <summary>The cohort predicate, beyond the scope's own filter; null reaches every record in scope.</summary>
  public Expression<Func<PerspectiveRow<TModel>, bool>>? Where { get; init; }

  /// <summary>This apply's options; every member inherits unless set.</summary>
  public CollectiveApplyCoverage Options { get; init; } = CollectiveApplyCoverage.Inherit;
}

/// <summary>
/// What one handler or one apply does differently from <see cref="CollectiveDefaults"/> (#3028 addendum A.2). Every member
/// defaults to inherit. Phase 0 of #3028 names it apart from <see cref="CollectiveApplyOptions"/>, which still carries the
/// execution policy; phase 1 decides whether the two merge.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveApplyCoverage {
  /// <summary>What this apply does with a soft-deleted record.</summary>
  public SoftDeletedRowTreatment SoftDeletedRows { get; init; }

  /// <summary>What this apply does with a record archived with its stream.</summary>
  public AbsentRowTreatment ArchivedRows { get; init; }

  /// <summary>What this apply does with a record evicted by row retention.</summary>
  public AbsentRowTreatment EvictedRows { get; init; }

  /// <summary>Inherit everything.</summary>
  public static CollectiveApplyCoverage Inherit { get; } = new();
}

/// <summary>What a recapture of a collective's decisions changed (#3028 addendum A.6).</summary>
/// <param name="Added">Records the apply now reaches and did not.</param>
/// <param name="Dropped">Records the apply reached and no longer does.</param>
/// <param name="Unchanged">Records whose decision did not change.</param>
/// <param name="Frozen">Records below their replay floor, whose decision is final.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveRecaptureResult(long Added, long Dropped, long Unchanged, long Frozen);

/// <summary>
/// Re-decides recorded collective applies under today's options and code (#3028 addendum A.6): a bounded, resumable pass,
/// with a dry run that counts and writes nothing.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public interface ICollectiveRecapture {
  /// <summary>Re-decides the applies of <paramref name="modelType"/>, or only <paramref name="applies"/> when given.</summary>
  /// <param name="modelType">The perspective model.</param>
  /// <param name="applies">The collective event ids to re-decide; null re-decides every apply of the model.</param>
  /// <param name="dryRun">Count only; write nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The counts per outcome.</returns>
  Task<CollectiveRecaptureResult> RunAsync(
      Type modelType, IReadOnlyList<Guid>? applies, bool dryRun, CancellationToken cancellationToken = default);
}
