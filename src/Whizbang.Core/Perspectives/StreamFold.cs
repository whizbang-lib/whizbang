// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>What a fold on read answers (#2674): the stream's model, or null when it has none the caller may see.</summary>
/// <typeparam name="TModel">The perspective's model.</typeparam>
/// <param name="Model">The model as of every committed and pending event, or null.</param>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldScopeTests.cs</tests>
public readonly record struct StreamFold<TModel>(TModel? Model) where TModel : class;
