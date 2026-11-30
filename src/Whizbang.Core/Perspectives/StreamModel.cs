// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The stream model of one perspective (#2640): its fold on read, given the events of the stream the open unit of work
/// has emitted and not committed.
/// </summary>
/// <typeparam name="TModel">The perspective's model.</typeparam>
/// <remarks>
/// Constructed by the registration the perspective runner generator emits for every perspective keyed by a single
/// stream, so an application never builds one; it injects <see cref="IStreamModel{TModel}"/>.
/// </remarks>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelTests.cs</tests>
public sealed class StreamModel<TModel> : IStreamModel<TModel> where TModel : class {
  private readonly IPerspectiveStreamFold<TModel> _fold;
  private readonly IServiceProvider _services;

  /// <summary>Creates the stream model over a perspective's fold.</summary>
  /// <param name="fold">The perspective's fold on read: its generated runner.</param>
  /// <param name="services">The scope the read runs in, which deserializes the unit of work's pending events.</param>
  public StreamModel(IPerspectiveStreamFold<TModel> fold, IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(fold);
    ArgumentNullException.ThrowIfNull(services);
    _fold = fold;
    _services = services;
  }

  /// <inheritdoc/>
  public Task<TModel?> GetAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    _fold.FoldAsync(streamId, PendingStreamEvents.Of(streamId, _fold.EventTypes, _services), cancellationToken);

  /// <inheritdoc/>
  public Task<TModel?> GetUnscopedAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
}
