// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Routes <typeparamref name="TEvent"/> to a set of a keyed perspective's rows of the event's own stream, as one
/// set-based statement: <c>UPDATE ... WHERE id = @stream AND (&lt;predicate&gt;)</c> or
/// <c>DELETE ... WHERE id = @stream AND (&lt;predicate&gt;)</c>. No rows are loaded and there is no C# <c>Apply</c>.
/// </summary>
/// <remarks>
/// The framework limits the statement to the event's stream, so a predicate only narrows the stream's rows. The setters
/// and the predicate follow the rules an <see cref="ICollectiveSpec{TModel}"/> does: they translate to SQL. Every one-row
/// change of the stream that came earlier in the batch is written before the statement runs.
/// </remarks>
/// <typeparam name="TModel">The row model.</typeparam>
/// <typeparam name="TEvent">The event routed to many rows.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_ARouteOneAndARouteMany_RouteEachEventAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ARouteManyUpdate_ChangesTheMatchingRowsOfItsStreamOnlyAsync</tests>
public interface IRouteMany<TModel, TEvent> : IKeyedPerspective<TModel>, IPerspectiveBase<TModel, TEvent>
    where TModel : class
    where TEvent : IEvent {
  /// <summary>The set-based change <paramref name="eventData"/> makes to its stream's rows.</summary>
  /// <param name="eventData">The event.</param>
  /// <returns>An update (<see cref="RowsChange.Update{TModel}"/>) or a delete (<see cref="RowsChange.Delete{TModel}"/>).</returns>
  RowsChange<TModel> Change(TEvent eventData);
}
