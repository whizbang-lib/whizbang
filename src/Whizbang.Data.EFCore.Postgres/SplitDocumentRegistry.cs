// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Linq.Expressions;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The projected document of each Split model (#2304): what a query whose result is <c>Select(r =&gt; r.Data)</c> reads in
/// place of the document alone, so the promoted fields, which in Split mode live only in their columns, come back with
/// their column values as they do on a whole-row read.
/// </summary>
/// <remarks>
/// <para>
/// A whole <c>PerspectiveRow&lt;TModel&gt;</c> is hydrated by <see cref="SplitModeChangeTrackerHydrator"/> once EF Core has
/// materialized it. A query that projects the document materializes only the <c>Data</c> complex property, so no
/// hydrator runs and the promoted fields keep the document's empty values. Generated code registers, for each model with
/// a Split field or a promoted jsonb field (which the mapped document leaves out in either mode, #2663), the columns the copy fills, read as an anonymous object of typed members
/// (<c>r =&gt; new { C0 = EF.Property&lt;T0&gt;(r, "c0"), ... }</c>), and the copy that puts them into the document, by
/// the hydrators' copy rules. The registry builds the projection from them,
/// <c>r =&gt; WithColumns(r.Data, new { ... })</c>, which the query interceptor substitutes when the document projection is
/// the query's last and only paging or an element operator follows it; EF Core reads the document and each column as a
/// projection column of its own and runs the copy on each result.
/// </para>
/// <para>
/// The columns are an object rather than an array (#2663): EF Core's PostgreSQL provider translates an array of values
/// into a database array, which needs one element type for every column, and refuses one over jsonb columns while the
/// query compiles. Each member of an object is read on its own, under its own column's type mapping and converter.
/// </para>
/// <para><strong>Zero reflection, AOT-safe</strong>: the column read is an expression the compiler built in generated code,
/// the projection is composed from it and an expression the compiler built here, and the copy is a compiled delegate;
/// lookups are keyed by the model type.</para>
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields#a-projected-document-carries-its-promoted-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/InitOnlyPhysicalFieldHydrationTests.ProjectedDocument.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitProjectionShapesIntegrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SplitDocumentRegistryTests.cs</tests>
public static class SplitDocumentRegistry {
  private static readonly ConcurrentDictionary<Type, (LambdaExpression Projection, Delegate Copy)> _registrations = new();

  /// <summary>Registers a Split model's projected document. Called by generated code at startup.</summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <typeparam name="TColumns">The object the promoted columns are read into: an anonymous type in generated code.</typeparam>
  /// <param name="columns">The row's promoted columns, each read as a member of one object.</param>
  /// <param name="withColumns">The copy of the columns into the document; returns the document to keep (a new instance
  /// for a model that is copied rather than assigned).</param>
  public static void Register<TModel, TColumns>(
      Expression<Func<PerspectiveRow<TModel>, TColumns>> columns, Func<TModel, TColumns, TModel> withColumns)
      where TModel : class {
    ArgumentNullException.ThrowIfNull(columns);
    ArgumentNullException.ThrowIfNull(withColumns);
    _registrations[typeof(TModel)] = (_projection(columns), withColumns);
  }

  /// <summary>
  /// The document with its promoted columns copied in: the call a registered projection makes, which EF Core runs on each
  /// result once it has read the document and the columns. A null document, a model with no registration, or columns of
  /// another shape than the registered ones, is returned as it is.
  /// </summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <typeparam name="TColumns">The object the promoted columns were read into.</typeparam>
  /// <param name="data">The document as stored.</param>
  /// <param name="columns">The promoted columns.</param>
  /// <returns>The document with the columns in it.</returns>
  [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(data))]
  public static TModel? WithColumns<TModel, TColumns>(TModel? data, TColumns columns) where TModel : class =>
    data is not null
      && _registrations.TryGetValue(typeof(TModel), out var registration)
      && registration.Copy is Func<TModel, TColumns, TModel> copy
      ? copy(data, columns)
      : data;

  /// <summary>The registered projection of <paramref name="modelType"/>, if it is a Split model.</summary>
  /// <param name="modelType">The perspective model type.</param>
  /// <param name="projection">The projection, when registered.</param>
  /// <returns>Whether one is registered.</returns>
  internal static bool TryGetProjection(Type modelType, out LambdaExpression projection) {
    var found = _registrations.TryGetValue(modelType, out var registration);
    projection = registration.Projection;
    return found;
  }

  // r => WithColumns(r.Data, <the columns' body>), over the columns' own row parameter. The call and the document's
  // member are taken from a lambda the compiler built, so nothing is looked up at run time; only their operands change.
  private static Expression<Func<PerspectiveRow<TModel>, TModel>> _projection<TModel, TColumns>(
      Expression<Func<PerspectiveRow<TModel>, TColumns>> columns) where TModel : class {
    Expression<Func<PerspectiveRow<TModel>, TColumns, TModel>> template = (row, read) => WithColumns(row.Data, read);
    var call = (MethodCallExpression)template.Body;
    var row = columns.Parameters[0];
    var data = ((MemberExpression)call.Arguments[0]).Update(row);
    return Expression.Lambda<Func<PerspectiveRow<TModel>, TModel>>(call.Update(null, [data, columns.Body]), row);
  }

  /// <summary>
  /// The document a generated copy fills: it starts from the stored document and ends holding the one to return, so the
  /// copy reads as the hydrators' do (<c>row.Data</c>).
  /// </summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="data">The stored document.</param>
  public sealed class Document<TModel>(TModel data) where TModel : class {
    /// <summary>The document: the stored one, then the one with the columns in it.</summary>
    public TModel Data { get; set; } = data;
  }
}
