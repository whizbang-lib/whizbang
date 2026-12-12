// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lenses;

/// <summary>
/// Intermediate interface providing scoped access to a single perspective model.
/// Returned by <see cref="ILensQuery{TModel}.Scope"/> and related methods
/// to enforce scope selection before querying.
/// </summary>
/// <typeparam name="TModel">The read model type to query.</typeparam>
/// <docs>fundamentals/lenses/scoped-queries#scoped-lens-access</docs>
/// <tests>Whizbang.Core.Tests/Lenses/ScopedLensAccessTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/FactoryOwnedLensQueryTests.cs:Scope_DelegatesToInnerWithSameArgAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/FactoryOwnedLensQueryTests.cs:DefaultScope_DelegatesToInnerPropertyAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreFilterableLensQueryScopedAccessTests.cs:Scope_Global_Query_ReturnsAllRowsAsync</tests>
public interface IScopedLensAccess<TModel> where TModel : class {
  /// <summary>
  /// Queryable access to full perspective rows with scope filters pre-applied.
  /// </summary>
  IQueryable<PerspectiveRow<TModel>> Query { get; }

  /// <summary>
  /// Fast single-item lookup by ID within the applied scope.
  /// Returns null if the item does not exist or is not visible in the current scope.
  /// </summary>
  /// <param name="id">Unique identifier.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The read model, or null if not found within scope.</returns>
  Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

  /// <summary>
  /// One soft-deleted life of a stream (#3063), by its stream and the id of the event that deleted it; null when there
  /// is none or it is not visible in the applied scope. <see cref="GetByIdAsync(Guid, CancellationToken)"/> reads the
  /// live record.
  /// </summary>
  /// <param name="id">The stream.</param>
  /// <param name="deletedId">The id of the event whose Apply deleted the record (<see cref="PerspectiveRow{TModel}.DeletedId"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The deleted record's model, or null.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteLensTests.cs:GetByIdAsync_WithADeletedId_ReadsThatLifeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/SoftDeleteLensDefaultsTests.cs:AStoreWithoutDeletedRecords_ReadsNoDeletedLifeAsync</tests>
  Task<TModel?> GetByIdAsync(Guid id, Guid deletedId, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <summary>
  /// The same access with soft-deleted records included beside the live ones (#3063). <see cref="Query"/> and
  /// <see cref="GetByIdAsync(Guid, CancellationToken)"/> read live records only by default; a deleted record shows
  /// <see cref="PerspectiveRow{TModel}.IsDeleted"/>.
  /// </summary>
  /// <remarks>The default implementation is for a store that keeps no deleted records, which has nothing more to show.</remarks>
  /// <returns>An access whose <see cref="Query"/> reads every record of every stream.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteLensTests.cs:IncludeDeleted_ReadsLiveAndDeletedRecordsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/SoftDeleteLensDefaultsTests.cs:AStoreWithoutDeletedRecords_IncludeDeleted_IsTheSameAccessAsync</tests>
  IScopedLensAccess<TModel> IncludeDeleted() => throw new NotImplementedException();

  /// <summary>The same access reading only soft-deleted records (#3063).</summary>
  /// <remarks>The default implementation is for a store that keeps no deleted records: it reads nothing.</remarks>
  /// <returns>An access whose <see cref="Query"/> reads deleted records only.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteLensTests.cs:OnlyDeleted_ReadsDeletedRecordsOnlyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Lenses/SoftDeleteLensDefaultsTests.cs:AStoreWithoutDeletedRecords_OnlyDeleted_ReadsNothingAsync</tests>
  IScopedLensAccess<TModel> OnlyDeleted() => NoDeletedRecords<TModel>.Instance;
}

/// <summary>The access a store with no deleted records gives for <see cref="IScopedLensAccess{TModel}.OnlyDeleted"/>.</summary>
internal sealed class NoDeletedRecords<TModel> : IScopedLensAccess<TModel> where TModel : class {
  public static readonly NoDeletedRecords<TModel> Instance = new();

  public IQueryable<PerspectiveRow<TModel>> Query => throw new NotImplementedException();

  public Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
