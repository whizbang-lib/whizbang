// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618 // ILensQuery<T>.Query is what the generated lens field resolves today.

using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>An event every baseline perspective names and the seed never publishes.</summary>
public sealed record BaselineTouched([property: StreamId] Guid Id) : IEvent;

/// <summary>Writes a whole <see cref="ScalarItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record ScalarItemSeeded([property: StreamId] Guid Id, ScalarItem Row) : IEvent;

public sealed class ScalarItemPerspective :
    IPerspectiveFor<ScalarItem, BaselineTouched>,
    IPerspectiveFor<ScalarItem, ScalarItemSeeded> {
  public ScalarItem Apply(ScalarItem currentData, BaselineTouched eventData) => currentData;

  public ScalarItem Apply(ScalarItem currentData, ScalarItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="ShapeItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record ShapeItemSeeded([property: StreamId] Guid Id, ShapeItem Row) : IEvent;

public sealed class ShapeItemPerspective :
    IPerspectiveFor<ShapeItem, BaselineTouched>,
    IPerspectiveFor<ShapeItem, ShapeItemSeeded> {
  public ShapeItem Apply(ShapeItem currentData, BaselineTouched eventData) => currentData;

  public ShapeItem Apply(ShapeItem currentData, ShapeItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="DictionaryItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record DictionaryItemSeeded([property: StreamId] Guid Id, DictionaryItem Row) : IEvent;

public sealed class DictionaryItemPerspective :
    IPerspectiveFor<DictionaryItem, BaselineTouched>,
    IPerspectiveFor<DictionaryItem, DictionaryItemSeeded> {
  public DictionaryItem Apply(DictionaryItem currentData, BaselineTouched eventData) => currentData;

  public DictionaryItem Apply(DictionaryItem currentData, DictionaryItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="PolymorphicItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record PolymorphicItemSeeded([property: StreamId] Guid Id, PolymorphicItem Row) : IEvent;

public sealed class PolymorphicItemPerspective :
    IPerspectiveFor<PolymorphicItem, BaselineTouched>,
    IPerspectiveFor<PolymorphicItem, PolymorphicItemSeeded> {
  public PolymorphicItem Apply(PolymorphicItem currentData, BaselineTouched eventData) => currentData;

  public PolymorphicItem Apply(PolymorphicItem currentData, PolymorphicItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="VectorItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record VectorItemSeeded([property: StreamId] Guid Id, VectorItem Row) : IEvent;

public sealed class VectorItemPerspective :
    IPerspectiveFor<VectorItem, BaselineTouched>,
    IPerspectiveFor<VectorItem, VectorItemSeeded> {
  public VectorItem Apply(VectorItem currentData, BaselineTouched eventData) => currentData;

  public VectorItem Apply(VectorItem currentData, VectorItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="PhysicalExtractedItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record PhysicalExtractedItemSeeded([property: StreamId] Guid Id, PhysicalExtractedItem Row) : IEvent;

public sealed class PhysicalExtractedItemPerspective :
    IPerspectiveFor<PhysicalExtractedItem, BaselineTouched>,
    IPerspectiveFor<PhysicalExtractedItem, PhysicalExtractedItemSeeded> {
  public PhysicalExtractedItem Apply(PhysicalExtractedItem currentData, BaselineTouched eventData) => currentData;

  public PhysicalExtractedItem Apply(PhysicalExtractedItem currentData, PhysicalExtractedItemSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="PhysicalSplitItem"/> row, the way the seed writes every baseline row.</summary>
public sealed record PhysicalSplitItemSeeded([property: StreamId] Guid Id, PhysicalSplitItem Row) : IEvent;

public sealed class PhysicalSplitItemPerspective :
    IPerspectiveFor<PhysicalSplitItem, BaselineTouched>,
    IPerspectiveFor<PhysicalSplitItem, PhysicalSplitItemSeeded> {
  public PhysicalSplitItem Apply(PhysicalSplitItem currentData, BaselineTouched eventData) => currentData;

  public PhysicalSplitItem Apply(PhysicalSplitItem currentData, PhysicalSplitItemSeeded eventData) => eventData.Row;
}

/// <summary>
/// Opens a protected row. Protected rows are written only by the perspective pipeline, which names the service's keys
/// for the documents it writes, so the seed publishes this rather than writing the row.
/// </summary>
public sealed record ProtectedItemOpened : IEvent {
  [StreamId, DataSubjectId]
  public required Guid Id { get; init; }
  public string Name { get; init; } = "";

  [Protected(DataClass.PersonalData)]
  public string Nickname { get; init; } = "";

  [Protected(DataClass.PersonalData)]
  public string? Secret { get; init; }

  [Protected(DataClass.PersonalData, purpose: "Contact")]
  public string? Email { get; init; }
}

public sealed class ProtectedItemPerspective :
    IPerspectiveFor<ProtectedItem, BaselineTouched>,
    IPerspectiveFor<ProtectedItem, ProtectedItemOpened> {
  public ProtectedItem Apply(ProtectedItem currentData, BaselineTouched eventData) => currentData;

  public ProtectedItem Apply(ProtectedItem currentData, ProtectedItemOpened eventData) => new() {
    Id = eventData.Id,
    Name = eventData.Name,
    Nickname = eventData.Nickname,
    Secret = eventData.Secret,
    Email = eventData.Email,
  };
}

/// <summary>Writes a whole <see cref="OrderReadModel"/> row, the way the seed writes every baseline row.</summary>
public sealed record OrderReadModelSeeded([property: StreamId] Guid Id, OrderReadModel Row) : IEvent;

public sealed class OrderReadModelPerspective :
    IPerspectiveFor<OrderReadModel, BaselineTouched>,
    IPerspectiveFor<OrderReadModel, OrderReadModelSeeded> {
  public OrderReadModel Apply(OrderReadModel currentData, BaselineTouched eventData) => currentData;

  public OrderReadModel Apply(OrderReadModel currentData, OrderReadModelSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="ProductReadModel"/> row, the way the seed writes every baseline row.</summary>
public sealed record ProductReadModelSeeded([property: StreamId] Guid Id, ProductReadModel Row) : IEvent;

public sealed class ProductReadModelPerspective :
    IPerspectiveFor<ProductReadModel, BaselineTouched>,
    IPerspectiveFor<ProductReadModel, ProductReadModelSeeded> {
  public ProductReadModel Apply(ProductReadModel currentData, BaselineTouched eventData) => currentData;

  public ProductReadModel Apply(ProductReadModel currentData, ProductReadModelSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="ProductDto"/> row, the way the seed writes every baseline row.</summary>
public sealed record ProductDtoSeeded([property: StreamId] Guid Id, ProductDto Row) : IEvent;

public sealed class ProductDtoPerspective :
    IPerspectiveFor<ProductDto, BaselineTouched>,
    IPerspectiveFor<ProductDto, ProductDtoSeeded> {
  public ProductDto Apply(ProductDto currentData, BaselineTouched eventData) => currentData;

  public ProductDto Apply(ProductDto currentData, ProductDtoSeeded eventData) => eventData.Row;
}

/// <summary>Writes a whole <see cref="InventoryLevelDto"/> row, the way the seed writes every baseline row.</summary>
public sealed record InventoryLevelDtoSeeded([property: StreamId] Guid Id, InventoryLevelDto Row) : IEvent;

public sealed class InventoryLevelDtoPerspective :
    IPerspectiveFor<InventoryLevelDto, BaselineTouched>,
    IPerspectiveFor<InventoryLevelDto, InventoryLevelDtoSeeded> {
  public InventoryLevelDto Apply(InventoryLevelDto currentData, BaselineTouched eventData) => currentData;

  public InventoryLevelDto Apply(InventoryLevelDto currentData, InventoryLevelDtoSeeded eventData) => eventData.Row;
}

// The lenses, each exposing every part of the row so the baseline sees the whole filter and sort surface. The three
// transport-test lenses keep their own settings (paging, filter-only) and the transport's default scope.

[GraphQLLens(QueryName = "scalarItems", Scope = GraphQLLensScopes.All)]
public interface IScalarItemLens : ILensQuery<ScalarItem>;

// A lens whose implementation customizes its query (#3166): it keeps reading through it on both engines (WHIZ066).
#pragma warning disable WHIZ066 // Custom on purpose: the baseline proves the custom logic runs on every engine.
[GraphQLLens(QueryName = "countedItems", Scope = GraphQLLensScopes.All)]
public interface ICountedItemLens : ILensQuery<ScalarItem>;
#pragma warning restore WHIZ066

[GraphQLLens(QueryName = "shapeItems", Scope = GraphQLLensScopes.All)]
public interface IShapeItemLens : ILensQuery<ShapeItem>;

[GraphQLLens(QueryName = "dictionaryItems", Scope = GraphQLLensScopes.All)]
public interface IDictionaryItemLens : ILensQuery<DictionaryItem>;

[GraphQLLens(QueryName = "polymorphicItems", Scope = GraphQLLensScopes.All)]
public interface IPolymorphicItemLens : ILensQuery<PolymorphicItem>;

[GraphQLLens(QueryName = "vectorItems", Scope = GraphQLLensScopes.All)]
public interface IVectorItemLens : ILensQuery<VectorItem>;

[GraphQLLens(QueryName = "physicalExtractedItems", Scope = GraphQLLensScopes.All)]
public interface IPhysicalExtractedItemLens : ILensQuery<PhysicalExtractedItem>;

[GraphQLLens(QueryName = "physicalSplitItems", Scope = GraphQLLensScopes.All)]
public interface IPhysicalSplitItemLens : ILensQuery<PhysicalSplitItem>;

[GraphQLLens(QueryName = "protectedItems", Scope = GraphQLLensScopes.All)]
public interface IProtectedItemLens : ILensQuery<ProtectedItem>;

[GraphQLLens(QueryName = "orders")]
public interface IOrderLens : ILensQuery<OrderReadModel>;

[GraphQLLens(QueryName = "products", EnablePaging = true, DefaultPageSize = 10, MaxPageSize = 50)]
public interface IProductLens : ILensQuery<ProductReadModel>;

[GraphQLLens(QueryName = "filteredItems", EnableFiltering = true, EnableSorting = false, EnablePaging = false)]
public interface IFilterOnlyLens : ILensQuery<OrderReadModel>;

[GraphQLLens(QueryName = "catalogProducts")]
public interface ICatalogProductLens : ILensQuery<ProductDto>;

[GraphQLLens(QueryName = "catalogInventory")]
public interface ICatalogInventoryLens : ILensQuery<InventoryLevelDto>;

/// <summary>A lens interface answered by the model's registered lens query, the way an application implements one.</summary>
public abstract class DelegatingLens<TModel>(ILensQuery<TModel> inner) : ILensQuery<TModel> where TModel : class {
  public IScopedLensAccess<TModel> Scope(QueryScope scope) => inner.Scope(scope);
  public IScopedLensAccess<TModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);
  public IScopedLensAccess<TModel> DefaultScope => inner.DefaultScope;
  public virtual IQueryable<PerspectiveRow<TModel>> Query => inner.Query;
  public Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
}

public sealed class ScalarItemLens(ILensQuery<ScalarItem> inner) : DelegatingLens<ScalarItem>(inner), IScalarItemLens;

/// <summary>The scalar items counted more than once: logic of the lens's own, which no engine may skip.</summary>
public sealed class CountedItemLens(ILensQuery<ScalarItem> inner) : DelegatingLens<ScalarItem>(inner), ICountedItemLens {
  public override IQueryable<PerspectiveRow<ScalarItem>> Query => base.Query.Where(row => row.Data.Count > 1);
}
public sealed class ShapeItemLens(ILensQuery<ShapeItem> inner) : DelegatingLens<ShapeItem>(inner), IShapeItemLens;
public sealed class DictionaryItemLens(ILensQuery<DictionaryItem> inner) : DelegatingLens<DictionaryItem>(inner), IDictionaryItemLens;
public sealed class PolymorphicItemLens(ILensQuery<PolymorphicItem> inner) : DelegatingLens<PolymorphicItem>(inner), IPolymorphicItemLens;
public sealed class VectorItemLens(ILensQuery<VectorItem> inner) : DelegatingLens<VectorItem>(inner), IVectorItemLens;
public sealed class PhysicalExtractedItemLens(ILensQuery<PhysicalExtractedItem> inner) : DelegatingLens<PhysicalExtractedItem>(inner), IPhysicalExtractedItemLens;
public sealed class PhysicalSplitItemLens(ILensQuery<PhysicalSplitItem> inner) : DelegatingLens<PhysicalSplitItem>(inner), IPhysicalSplitItemLens;
public sealed class ProtectedItemLens(ILensQuery<ProtectedItem> inner) : DelegatingLens<ProtectedItem>(inner), IProtectedItemLens;
public sealed class OrderLens(ILensQuery<OrderReadModel> inner) : DelegatingLens<OrderReadModel>(inner), IOrderLens;
public sealed class ProductLens(ILensQuery<ProductReadModel> inner) : DelegatingLens<ProductReadModel>(inner), IProductLens;
public sealed class FilterOnlyLens(ILensQuery<OrderReadModel> inner) : DelegatingLens<OrderReadModel>(inner), IFilterOnlyLens;
public sealed class CatalogProductLens(ILensQuery<ProductDto> inner) : DelegatingLens<ProductDto>(inner), ICatalogProductLens;
public sealed class CatalogInventoryLens(ILensQuery<InventoryLevelDto> inner) : DelegatingLens<InventoryLevelDto>(inner), ICatalogInventoryLens;

/// <summary>Counts reads of a host's replacement lens query.</summary>
public sealed class ReplacedLensQueryReads {
  private int _count;

  /// <summary>The reads so far.</summary>
  public int Count => Volatile.Read(ref _count);

  /// <summary>Records one read.</summary>
  public void Read() => Interlocked.Increment(ref _count);
}

/// <summary>
/// A host's own lens query for <see cref="OrderReadModel"/>, in place of Whizbang's: it reads through Whizbang's and
/// records each read, so a test sees that it ran.
/// </summary>
public sealed class ReplacedOrderLensQuery(ILensQuery<OrderReadModel> inner, ReplacedLensQueryReads reads)
    : DelegatingLens<OrderReadModel>(inner) {
  /// <inheritdoc/>
  public override IQueryable<PerspectiveRow<OrderReadModel>> Query {
    get {
      reads.Read();
      return base.Query;
    }
  }
}
