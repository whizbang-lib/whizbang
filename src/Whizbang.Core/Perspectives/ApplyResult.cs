// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1000 // Do not declare static members on generic types - factory methods provide cleaner API

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Result of applying an event to a perspective, containing an optional model and action.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Usage Pattern:</strong>
/// </para>
/// <para>
/// This struct provides a unified way to return both a model and an action from Apply methods.
/// It supports implicit conversions from common patterns for cleaner code.
/// </para>
/// <para>
/// <strong>Implicit Conversions:</strong>
/// </para>
/// <list type="bullet">
/// <item><c>TModel</c> → <c>ApplyResult&lt;TModel&gt;</c> with <c>Action = None</c></item>
/// <item><c>ModelAction</c> → <c>ApplyResult&lt;TModel&gt;</c> with <c>Model = null</c></item>
/// <item><c>(TModel?, ModelAction)</c> → <c>ApplyResult&lt;TModel&gt;</c></item>
/// </list>
/// <para>
/// <strong>Return Type Semantics:</strong>
/// </para>
/// <list type="bullet">
/// <item><c>Model != null, Action = None</c> → Update the model</item>
/// <item><c>Model = null, Action = None</c> → No change (skip update)</item>
/// <item><c>Action = Delete</c> → Soft delete: the live record becomes a deleted record; later events are skipped</item>
/// <item><c>Action = Purge</c> → Hard delete (remove every record); later events on the stream are skipped</item>
/// <item><c>Action = Resurrect</c> → Recreate a purged row, or start a new life on a deleted stream (an ordinary update otherwise)</item>
/// <item><c>Action = Undelete</c> → Make the most recent deleted record live again (a reported conflict on a live stream)</item>
/// </list>
/// </remarks>
/// <typeparam name="TModel">The perspective model type.</typeparam>
/// <example>
/// <para><strong>Using static factory methods:</strong></para>
/// <code>
/// public ApplyResult&lt;OrderView&gt; Apply(OrderView current, OrderArchived @event) {
///   if (@event.ShouldPurge)
///     return ApplyResult&lt;OrderView&gt;.Purge();
///   return ApplyResult&lt;OrderView&gt;.Update(current with { ArchivedAt = @event.ArchivedAt });
/// }
/// </code>
/// </example>
/// <example>
/// <para><strong>Using implicit conversions:</strong></para>
/// <code>
/// // Return model directly - implicit conversion to ApplyResult with None action
/// public ApplyResult&lt;OrderView&gt; Apply(OrderView current, OrderUpdated @event) {
///   return current with { UpdatedAt = @event.UpdatedAt };
/// }
///
/// // Return action directly - implicit conversion to ApplyResult with null model
/// public ApplyResult&lt;OrderView&gt; Apply(OrderView current, OrderCanceled @event) {
///   return ModelAction.Delete;
/// }
///
/// // Return tuple - implicit conversion to ApplyResult
/// public ApplyResult&lt;OrderView&gt; Apply(OrderView current, OrderArchived @event) {
///   return (current with { ArchivedAt = @event.ArchivedAt }, ModelAction.None);
/// }
/// </code>
/// </example>
/// <remarks>
/// Initializes a new instance of the <see cref="ApplyResult{TModel}"/> struct.
/// </remarks>
/// <param name="model">The model to update, or null.</param>
/// <param name="action">The action to perform. Defaults to <see cref="ModelAction.None"/>.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyResultTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRunnerModelActionTests.cs</tests>
public readonly struct ApplyResult<TModel>(TModel? model, ModelAction action = ModelAction.None) where TModel : class {
  /// <summary>
  /// Gets the model to update, or null if no update is needed or deletion is requested.
  /// </summary>
  public TModel? Model { get; } = model;

  /// <summary>
  /// Gets the action to perform on the model.
  /// </summary>
  public ModelAction Action { get; } = action;

  /// <summary>
  /// Creates a result indicating no change (skip update).
  /// </summary>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with null model and <see cref="ModelAction.None"/>.</returns>
  public static ApplyResult<TModel> None() => new(null, ModelAction.None);

  /// <summary>
  /// Creates a result indicating a soft delete: the live record becomes a deleted record holding the current model.
  /// </summary>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with null model and <see cref="ModelAction.Delete"/>.</returns>
  public static ApplyResult<TModel> Delete() => new(null, ModelAction.Delete);

  /// <summary>
  /// Creates a result indicating hard delete (remove row from database).
  /// </summary>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with null model and <see cref="ModelAction.Purge"/>.</returns>
  public static ApplyResult<TModel> Purge() => new(null, ModelAction.Purge);

  /// <summary>
  /// Creates a result that recreates the row of a purged stream. A purged stream stays purged: every
  /// later event on it is skipped unless its Apply returns this. On a stream that is not purged it is an
  /// ordinary update.
  /// </summary>
  /// <param name="model">The model the row is recreated with.</param>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with the specified model and <see cref="ModelAction.Resurrect"/>.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyResultTests.cs:ApplyResult_Resurrect_ReturnsModelWithResurrectActionAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PurgeStaysPurgedTests.cs:Resurrect_OnPurgedStream_RecreatesRow_AndClearsMarkerAsync</tests>
  public static ApplyResult<TModel> Resurrect(TModel model) => new(model, ModelAction.Resurrect);

  /// <summary>
  /// Creates a result that undoes a soft delete: the stream's most recent deleted record becomes live again and folding
  /// continues from its state. A reported conflict, changing nothing, while the stream has a live record.
  /// </summary>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with null model and <see cref="ModelAction.Undelete"/>.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyResultTests.cs:ApplyResult_Undelete_ReturnsNullModelWithUndeleteActionAsync</tests>
  public static ApplyResult<TModel> Undelete() => new(null, ModelAction.Undelete);

  /// <summary>
  /// Creates a result that undoes a soft delete and continues from <paramref name="model"/>: the stream's most recent
  /// deleted record becomes live again holding it. A reported conflict, changing nothing, while the stream has a live
  /// record.
  /// </summary>
  /// <param name="model">The model the restored record holds.</param>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with the specified model and <see cref="ModelAction.Undelete"/>.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyResultTests.cs:ApplyResult_UndeleteWithModel_ReturnsModelWithUndeleteActionAsync</tests>
  public static ApplyResult<TModel> Undelete(TModel model) => new(model, ModelAction.Undelete);

  /// <summary>
  /// Creates a result indicating the model should be updated.
  /// </summary>
  /// <param name="model">The updated model.</param>
  /// <returns>An <see cref="ApplyResult{TModel}"/> with the specified model and <see cref="ModelAction.None"/>.</returns>
  public static ApplyResult<TModel> Update(TModel model) => new(model, ModelAction.None);

  /// <summary>
  /// Implicitly converts a model to an <see cref="ApplyResult{TModel}"/> with <see cref="ModelAction.None"/>.
  /// </summary>
  /// <param name="model">The model to convert.</param>
  public static implicit operator ApplyResult<TModel>(TModel model) => new(model);

  /// <summary>
  /// Implicitly converts a <see cref="ModelAction"/> to an <see cref="ApplyResult{TModel}"/> with null model.
  /// </summary>
  /// <param name="action">The action to convert.</param>
  public static implicit operator ApplyResult<TModel>(ModelAction action) => new(null, action);

  /// <summary>
  /// Implicitly converts a tuple to an <see cref="ApplyResult{TModel}"/>.
  /// </summary>
  /// <param name="tuple">The tuple containing model and action.</param>
  public static implicit operator ApplyResult<TModel>((TModel?, ModelAction) tuple) => new(tuple.Item1, tuple.Item2);
}
