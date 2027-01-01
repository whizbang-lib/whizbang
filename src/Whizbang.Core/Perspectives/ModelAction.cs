// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Specifies what action to take on a perspective model after an Apply method executes.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Usage Pattern:</strong>
/// </para>
/// <para>
/// An Apply returns an action through <see cref="ApplyResult{TModel}"/>, the return
/// <see cref="IPerspectiveWithActionsFor{TModel, TEvent1}"/> declares. <see cref="ApplyResult{TModel}"/> converts
/// implicitly from a <see cref="ModelAction"/>, so <c>return ModelAction.Purge;</c> is a complete Apply body. List the
/// events that delete or purge under <c>IPerspectiveWithActionsFor</c>; one class may implement it alongside
/// <c>IPerspectiveFor</c>, each any number of times.
/// </para>
/// <para>
/// <strong>Delete vs Purge:</strong>
/// </para>
/// <para>
/// <c>Delete</c> is a framework-owned soft delete: the runner moves the stream's live record aside as a deleted record,
/// keyed by the deleting event's id and dated at that event's time, holding the model returned with the action (or the
/// current model). Reads return live records by default, later events on the stream are skipped (logged and counted)
/// until an Apply returns <see cref="Undelete"/> or <see cref="Resurrect"/>, and a rebuild produces the same records.
/// </para>
/// <para>
/// <c>Purge</c> performs a hard delete by removing the row from the database entirely.
/// Use this only when data retention is not required.
/// </para>
/// </remarks>
/// <example>
/// <para><strong>Returning an action from Apply:</strong></para>
/// <code>
/// public class OrderPerspective :
///     IPerspectiveFor&lt;OrderView, OrderPlaced&gt;,
///     IPerspectiveWithActionsFor&lt;OrderView, OrderCanceled&gt; {
///   public OrderView Apply(OrderView current, OrderPlaced @event) =&gt; current with { Status = "Placed" };
///
///   public ApplyResult&lt;OrderView&gt; Apply(OrderView current, OrderCanceled @event) {
///     return ModelAction.Delete;  // Keeps the row; converts implicitly to ApplyResult&lt;OrderView&gt;
///   }
/// }
/// </code>
/// </example>
/// <docs>fundamentals/perspectives/perspectives-with-actions</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ModelActionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRunnerModelActionTests.cs</tests>
public enum ModelAction {
  /// <summary>
  /// No action - keep the model as-is or use the returned model.
  /// This is the default value.
  /// </summary>
  None = 0,

  /// <summary>
  /// Soft delete: the stream's live record becomes a deleted record, keyed by this event's id and dated at its time,
  /// holding the model returned alongside the action or the current model. Later events on the stream are skipped
  /// (logged and counted) until an Apply returns <see cref="Undelete"/> or <see cref="Resurrect"/>.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  Delete = 1,

  /// <summary>
  /// Hard delete - remove the model from the database entirely.
  /// Use only when data retention is not required.
  /// </summary>
  /// <remarks>
  /// A purged stream stays purged: the framework records the purge, and a later event on the stream is
  /// skipped (logged and counted) instead of being applied to an empty model. Only an Apply that returns
  /// <see cref="Resurrect"/> brings the row back.
  /// </remarks>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  Purge = 2,

  /// <summary>
  /// Start the stream over. On a purged stream it recreates the row with the returned model and forgets the purge; a
  /// <c>Resurrect</c> with no model is skipped like any other event on a purged stream. On a soft-deleted stream it
  /// starts a new life: a new live record from the returned model (an empty model when none is returned), with the
  /// deleted records kept beside it. On a live stream it is an ordinary update.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  Resurrect = 3,

  /// <summary>
  /// Undo a soft delete: the stream's most recent deleted record becomes its live record again, and folding continues
  /// from its state (or from the model returned alongside the action). Allowed only while the stream has no live
  /// record; on a live stream it is a reported conflict (logged and counted) and nothing changes.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  Undelete = 4
}
