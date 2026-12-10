// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// A keyed perspective: one stream projected into many rows of <typeparamref name="TModel"/>, each addressed by the
/// stream plus the row-key parts the model declares with <see cref="RowKeyAttribute"/>.
/// </summary>
/// <remarks>
/// Each event is routed by one interface: <see cref="IRouteOne{TModel, TEvent}"/> to one row, or
/// <see cref="IRouteMany{TModel, TEvent}"/> to a set of the stream's rows. Both extend this interface, so implementing a
/// route makes the perspective keyed; listing it as well changes nothing.
/// </remarks>
/// <typeparam name="TModel">The row model: one <see cref="StreamIdAttribute"/> and at least one <see cref="RowKeyAttribute"/>.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_ARouteOneAndARouteMany_RouteEachEventAsync</tests>
#pragma warning disable S2326 // TModel names the model the perspective keys; the interface is a marker the generator reads
public interface IKeyedPerspective<TModel> : IPerspectiveBase<TModel> where TModel : class;
#pragma warning restore S2326
