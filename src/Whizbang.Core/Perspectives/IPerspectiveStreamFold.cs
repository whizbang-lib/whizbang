// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// A perspective's fold on read (#2640): the model of one stream as of every event committed to it, read from the
/// stored row and the position it was last applied at, then folded in memory with the stream's later events and the
/// caller's pending ones. Nothing is written and nothing waits for the perspective worker.
/// </summary>
/// <typeparam name="TModel">The perspective's model.</typeparam>
/// <remarks>
/// Implemented by every generated perspective runner through <see cref="PerspectiveRunnerBase{TPerspective, TModel}"/>, and
/// reached through <see cref="IStreamModel{TModel}"/>, which the generator registers for each perspective keyed by a single
/// stream. Application code injects <see cref="IStreamModel{TModel}"/> and never this interface.
/// </remarks>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldTests.cs</tests>
public interface IPerspectiveStreamFold<TModel> where TModel : class {
  /// <summary>The event types the perspective folds; a pending event of any other type is not folded.</summary>
  IReadOnlyList<Type> EventTypes { get; }

  /// <summary>
  /// The model of <paramref name="streamId"/> as of every event committed to it, with <paramref name="pendingEvents"/>
  /// folded after them, or null when the stream has no model.
  /// </summary>
  /// <param name="streamId">The stream whose model is read.</param>
  /// <param name="pendingEvents">Events of the stream the caller's unit of work holds and has not committed, in the order
  /// they were emitted. One that is already committed is folded once.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <exception cref="StreamModelReadException">An Apply threw, or the row changed under every read; retrying can succeed.</exception>
  Task<TModel?> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken = default);

  /// <summary>
  /// The model of <paramref name="streamId"/> as of every event committed to it, with <paramref name="pendingEvents"/>
  /// folded after them, as <paramref name="options"/> asks for it (#2674): with a scope, a model whose row would not pass
  /// it is answered as none.
  /// </summary>
  /// <param name="streamId">The stream whose model is read.</param>
  /// <param name="pendingEvents">Events of the stream the caller's unit of work holds and has not committed, in the order
  /// they were emitted. One that is already committed is folded once.</param>
  /// <param name="options">The caller's scope, or <see cref="StreamFoldOptions.Unscoped"/>.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The fold.</returns>
  /// <exception cref="StreamModelReadException">An Apply threw, or the row changed under every read; retrying can succeed.</exception>
  /// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldScopeTests.cs</tests>
  Task<StreamFold<TModel>> FoldAsync(
      Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options, CancellationToken cancellationToken = default);
}
