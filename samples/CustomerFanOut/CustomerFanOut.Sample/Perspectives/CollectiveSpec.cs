// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Perspectives;

namespace CustomerFanOut.Sample.Perspectives;

/// <summary>
/// The consumer-owned spec a fan-out <c>Apply</c> returns: the setters, as a collective handler returns them. Whizbang
/// ships no built-in record, so a project keeps its own one-line wrapper.
/// </summary>
/// <typeparam name="TModel">The perspective's model.</typeparam>
/// <param name="Setters">The assignments the set-based update makes.</param>
public sealed record CollectiveSpec<TModel>(Expression<Action<ICollectiveSetters<TModel>>> Setters) : ICollectiveSpec<TModel>
    where TModel : class;
