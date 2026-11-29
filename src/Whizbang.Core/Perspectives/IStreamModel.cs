// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The model of one stream as of every event committed to it (#2640): what a command receptor validates against when it
/// must see the events its stream's earlier commands appended, which a perspective may not have applied yet.
/// </summary>
/// <typeparam name="TModel">The model of a perspective keyed by a single stream.</typeparam>
/// <remarks>
/// <para>
/// The read is a fold: the stored row and the position it was last applied at, then the stream's later committed events
/// and the events this unit of work emitted and has not committed, applied in memory with the perspective's own Apply
/// methods. Nothing is written, nothing waits for the perspective worker, and it answers the same on every instance.
/// </para>
/// <para>
/// Registered by the generator for every perspective keyed by a single stream; inject it. A model maintained by a global
/// (multi-stream) perspective, or by more than one perspective, has none, and asking for it is reported at build time
/// (WHIZ901).
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelTests.cs</tests>
public interface IStreamModel<TModel> where TModel : class {
  /// <summary>The model of <paramref name="streamId"/> as of its latest events, or null when the stream has none.</summary>
  /// <param name="streamId">The stream whose model is read: the message's own stream.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <exception cref="StreamModelReadException">The model could not be read as of its latest events; retry the message.</exception>
  Task<TModel?> GetAsync(Guid streamId, CancellationToken cancellationToken = default);
}
