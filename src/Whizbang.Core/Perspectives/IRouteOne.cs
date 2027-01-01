// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Routes <typeparamref name="TEvent"/> to exactly one row of a keyed perspective: the framework loads the row
/// (stream id, row key), or a new one with defaults and its key fields set, runs <see cref="Apply"/>, and upserts it.
/// </summary>
/// <remarks>
/// <para>
/// The row is picked by a <c>RowKey(TEvent)</c> method beside this interface, returning the key part (a bare type for a
/// one-part key) or a tuple of the parts in <see cref="RowKeyAttribute.Order"/>:
/// <c>public Guid RowKey(AssignmentProposed e) =&gt; e.ItemId;</c>. No generic interface can declare a return type that
/// is "the model's key", so the generator finds the method by name at build time, checks it returns the key parts' types
/// in order (WHIZ194), and calls it directly: nothing is looked up at run time.
/// </para>
/// <para>
/// <see cref="Apply"/> is pure, as every perspective <c>Apply</c> is. After it returns, the framework writes the stream id
/// and the routed key into the row, so the row's key fields are never <see cref="Apply"/>'s to change.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The row model.</typeparam>
/// <typeparam name="TEvent">The event routed to one row.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_ARouteOneAndARouteMany_RouteEachEventAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ARouteOneEvent_CreatesThenUpdatesExactlyOneRowAsync</tests>
public interface IRouteOne<TModel, TEvent> : IKeyedPerspective<TModel>, IPerspectiveBase<TModel, TEvent>
    where TModel : class
    where TEvent : IEvent {
  /// <summary>Applies <paramref name="eventData"/> to its row. Pure: no I/O, no side effects, deterministic.</summary>
  /// <param name="current">The row: the stored one, or a new one with defaults and its key fields already set.</param>
  /// <param name="eventData">The event.</param>
  /// <returns>The row after the event. Its key fields are rewritten by the framework.</returns>
  TModel Apply(TModel current, TEvent eventData);
}
