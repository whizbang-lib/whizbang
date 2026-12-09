// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The stream model of one perspective (#2640): its fold on read, given the events of the stream the open unit of work
/// has emitted and not committed, under the caller's scope (#2674).
/// </summary>
/// <typeparam name="TModel">The perspective's model.</typeparam>
/// <remarks>
/// Constructed by the registration the perspective runner generator emits for every perspective keyed by a single
/// stream, so an application never builds one; it injects <see cref="IStreamModel{TModel}"/>.
/// </remarks>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/StreamModelComponentTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelScopeTests.cs</tests>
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
    _readAsync(streamId, _callersScope(), cancellationToken);

  /// <inheritdoc/>
  public Task<TModel?> GetUnscopedAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    _readAsync(streamId, StreamFoldOptions.Unscoped, cancellationToken);

  private async Task<TModel?> _readAsync(Guid streamId, StreamFoldOptions options, CancellationToken cancellationToken) {
    // #2659: inside a handling the read also takes the stream's version, which the handling carries to its first append
    // to the stream; outside one nothing would carry it, so none is read.
    var reads = StreamReads.Current;
    var asked = reads is null ? options : options with { ReadsStreamVersion = true };
    var fold = await _fold.FoldAsync(streamId, PendingStreamEvents.Of(streamId, _fold.EventTypes, _services), asked, cancellationToken)
      .ConfigureAwait(false);
    if (reads is not null && fold.StreamVersion is { } version) {
      reads.Observe(streamId, version);
    }
    return fold.Model;
  }

  /// <summary>
  /// The caller's scope, built as a lens's default scope builds it (#2674): <see cref="WhizbangCoreOptions.DefaultQueryScope"/>
  /// (Tenant when nothing is configured) over the ambient scope context. Global needs no context; any other scope refuses a
  /// caller whose context is missing or lacks a value the scope filters by, before anything is read.
  /// </summary>
  private StreamFoldOptions _callersScope() {
    var queryScope = _services.GetService<IOptions<WhizbangCoreOptions>>()?.Value.DefaultQueryScope ?? QueryScope.Tenant;
    var filters = QueryScopeMapper.ToScopeFilter(queryScope);
    if (filters == ScopeFilters.None) {
      return StreamFoldOptions.Unscoped;
    }
    var context = _services.GetService<IScopeContextAccessor>()?.Current
      ?? throw new InvalidOperationException(
        $"IStreamModel<{TypeNameFormatter.SimpleName(typeof(TModel))}>.GetAsync applies the caller's scope ({queryScope}, the default query scope), " +
        "but no scope context is established. Establish the caller's scope context, or call GetUnscopedAsync for system " +
        "work that reads across scopes.");
    return new StreamFoldOptions { Scope = ScopeFilterBuilder.Build(filters, context) };
  }
}
