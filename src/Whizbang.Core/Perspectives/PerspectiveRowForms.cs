// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// How a perspective's runner turns a model into the row it writes: the physical column values, and the document with
/// a Split model's promoted fields stripped. One per read model, registered by the <c>[ModuleInitializer]</c> the
/// perspective runner generator emits for every perspective, from the same generated code the runner's own write calls.
/// </summary>
/// <remarks>
/// Anything that writes a read model's rows outside a runner (a test that seeds rows through the store, #2774) takes
/// the row from here, so the columns it writes and the document it stores are the runner's, never a copy of them that
/// a later storage change leaves behind.
/// </remarks>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowFormsTests.cs</tests>
public static class PerspectiveRowForms {
  /// <summary>Registers a read model's row form. Idempotent: the last registration wins.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="physicalFieldValues">The model's physical column values, or null for a model with none.</param>
  /// <param name="stripPhysicalFields">The model as its document is written.</param>
  public static void Register<TModel>(
      Func<TModel, Dictionary<string, object?>?> physicalFieldValues,
      Func<TModel, TModel> stripPhysicalFields) where TModel : class =>
    throw new NotImplementedException();

  /// <summary>The read model's row form, when a generated perspective registered one.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="form">The registered form, or null.</param>
  /// <returns>Whether the model is registered.</returns>
  public static bool TryGet<TModel>([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PerspectiveRowForm<TModel>? form)
      where TModel : class =>
    throw new NotImplementedException();
}

/// <summary>A read model's row form (<see cref="PerspectiveRowForms"/>).</summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowFormsTests.cs</tests>
public sealed class PerspectiveRowForm<TModel> where TModel : class {
  internal PerspectiveRowForm() { }

  /// <summary>
  /// The row the runner writes for <paramref name="model"/>: the document, stripped only when the model has physical
  /// fields (the runner strips after taking their values), and the physical column values, or null when it has none.
  /// </summary>
  /// <param name="model">The model.</param>
  /// <returns>The document and the physical values.</returns>
  public (TModel Document, Dictionary<string, object?>? PhysicalFieldValues) Of(TModel model) =>
    throw new NotImplementedException();
}
