// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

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
  private static readonly ConcurrentDictionary<Type, object> _forms = new();

  /// <summary>Registers a read model's row form. Idempotent: the last registration wins.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="physicalFieldValues">The model's physical column values, or null for a model with none.</param>
  /// <param name="stripPhysicalFields">The model as its document is written.</param>
  public static void Register<TModel>(
      Func<TModel, Dictionary<string, object?>?> physicalFieldValues,
      Func<TModel, TModel> stripPhysicalFields) where TModel : class {
    ArgumentNullException.ThrowIfNull(physicalFieldValues);
    ArgumentNullException.ThrowIfNull(stripPhysicalFields);
    _forms[typeof(TModel)] = new PerspectiveRowForm<TModel>(physicalFieldValues, stripPhysicalFields);
  }

  /// <summary>The read model's row form, when a generated perspective registered one.</summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="form">The registered form, or null.</param>
  /// <returns>Whether the model is registered.</returns>
  public static bool TryGet<TModel>([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PerspectiveRowForm<TModel>? form)
      where TModel : class {
    form = _forms.TryGetValue(typeof(TModel), out var registered) ? (PerspectiveRowForm<TModel>)registered : null;
    return form is not null;
  }

  /// <summary>
  /// The row a store writes for <paramref name="model"/> when its caller gave no physical values (#3179): the row the
  /// model's runner writes when a generated perspective registered its form, otherwise the model with no values.
  /// </summary>
  /// <remarks>
  /// Every perspective store's write without physical values takes its row from here, so a row written outside a runner
  /// (a seed, a migration, a test) fills the promoted columns the runner fills, and a Split model's document leaves them
  /// out, from the same generated code.
  /// </remarks>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="model">The model.</param>
  /// <returns>The document and the physical values, or the model and null.</returns>
  /// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
  public static (TModel Document, Dictionary<string, object?>? PhysicalFieldValues) RowOf<TModel>(TModel model) where TModel : class =>
    TryGet<TModel>(out var form) ? form.Of(model) : (model, null);
}

/// <summary>A read model's row form (<see cref="PerspectiveRowForms"/>).</summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowFormsTests.cs</tests>
public sealed class PerspectiveRowForm<TModel> where TModel : class {
  private readonly Func<TModel, Dictionary<string, object?>?> _physicalFieldValues;
  private readonly Func<TModel, TModel> _stripPhysicalFields;

  internal PerspectiveRowForm(Func<TModel, Dictionary<string, object?>?> physicalFieldValues, Func<TModel, TModel> stripPhysicalFields) {
    _physicalFieldValues = physicalFieldValues;
    _stripPhysicalFields = stripPhysicalFields;
  }

  /// <summary>
  /// The row the runner writes for <paramref name="model"/>: the document, stripped only when the model has physical
  /// fields (the runner strips after taking their values), and the physical column values, or null when it has none.
  /// </summary>
  /// <param name="model">The model.</param>
  /// <returns>The document and the physical values.</returns>
  public (TModel Document, Dictionary<string, object?>? PhysicalFieldValues) Of(TModel model) {
    var values = _physicalFieldValues(model);
    return (values is null ? model : _stripPhysicalFields(model), values);
  }
}
