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
  /// <summary>
  /// The model of <paramref name="streamId"/> as of its latest events, or null when the stream has none the caller may
  /// see: the read applies the caller's scope, as a lens's default scope does (#2674).
  /// </summary>
  /// <param name="streamId">The stream whose model is read: the message's own stream.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The model, or null when the stream has none or its row's scope does not pass the caller's.</returns>
  /// <remarks>
  /// The scope is <see cref="Configuration.WhizbangCoreOptions.DefaultQueryScope"/> (Tenant unless configured) over the
  /// ambient <see cref="Security.IScopeContextAccessor.Current"/>, the same filter <see cref="Lenses.ILensQuery{TModel}.DefaultScope"/>
  /// applies. It is judged on the scope the row has after the folded events, so a stream another tenant wrote, a row
  /// another tenant owns, and a row with no stored tenant all read as null, as the lens reads them. System work that
  /// reads across scopes calls <see cref="GetUnscopedAsync"/>.
  /// </remarks>
  /// <exception cref="StreamModelReadException">The model could not be read as of its latest events; retry the message.</exception>
  /// <exception cref="InvalidOperationException">The default scope filters by a value the ambient scope does not carry, or
  /// no scope context is established.</exception>
  /// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelScopeTests.cs</tests>
  Task<TModel?> GetAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// The model of <paramref name="streamId"/> as of its latest events whatever its scope, or null when the stream has
  /// none (#2674): the read for system work that must see every tenant's streams. Application code calls
  /// <see cref="GetAsync"/>, which applies the caller's scope.
  /// </summary>
  /// <param name="streamId">The stream whose model is read.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The model, or null when the stream has none.</returns>
  /// <exception cref="StreamModelReadException">The model could not be read as of its latest events; retry the message.</exception>
  /// <docs>fundamentals/perspectives/fold-on-read#reading-across-scopes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelScopeTests.cs</tests>
  Task<TModel?> GetUnscopedAsync(Guid streamId, CancellationToken cancellationToken = default);
}
