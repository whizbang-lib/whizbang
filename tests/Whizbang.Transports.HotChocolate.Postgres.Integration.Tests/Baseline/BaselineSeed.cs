// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The rows every baseline query reads. Each row has a label, and its stream id is derived from the label, so a query's
/// result is written and compared as labels. Rows labeled with a trailing <c>x</c> belong to the other tenant and must
/// never come back.
/// </summary>
public static class BaselineSeed {
  private static readonly Dictionary<string, Guid> _ids = new(StringComparer.Ordinal);
  private static readonly Dictionary<Guid, string> _labels = [];

  /// <summary>Strong ids the scalar rows carry.</summary>
  public static readonly BaselineRefId Ref1 = BaselineRefId.From(Guid.Parse("01900000-0000-7000-8000-0000000000a1"));

  /// <inheritdoc cref="Ref1"/>
  public static readonly BaselineRefId Ref2 = BaselineRefId.From(Guid.Parse("01900000-0000-7000-8000-0000000000a2"));

  /// <inheritdoc cref="Ref1"/>
  public static readonly BaselineRefId Ref3 = BaselineRefId.From(Guid.Parse("01900000-0000-7000-8000-0000000000a3"));

  /// <summary>Plain Guids the scalar rows carry.</summary>
  public static readonly Guid Guid1 = Guid.Parse("01900000-0000-7000-8000-0000000000b1");

  /// <inheritdoc cref="Guid1"/>
  public static readonly Guid Guid2 = Guid.Parse("01900000-0000-7000-8000-0000000000b2");

  /// <inheritdoc cref="Guid1"/>
  public static readonly Guid Guid3 = Guid.Parse("01900000-0000-7000-8000-0000000000b3");

  /// <summary>The stream id of the row labeled <paramref name="label"/>.</summary>
  public static Guid Id(string label) {
    lock (_ids) {
      if (!_ids.TryGetValue(label, out var id)) {
        // Ordered as the labels are registered, so an order by id is an order by registration.
        id = Guid.Parse("01900000-0000-7000-8000-" + (_ids.Count + 1).ToString("x12", CultureInfo.InvariantCulture));
        _ids[label] = id;
        _labels[id] = label;
      }
      return id;
    }
  }

  /// <summary>The label of the row whose stream id is <paramref name="id"/>, or the id itself when it is no row's.</summary>
  public static string LabelOf(Guid id) {
    lock (_ids) {
      return _labels.TryGetValue(id, out var label) ? label : id.ToString();
    }
  }

  private static DateTime _utc(int month, int day = 1) => new(2026, month, day, 0, 0, 0, DateTimeKind.Utc);

  /// <summary>The scalar rows.</summary>
  public static IReadOnlyList<ScalarItem> Scalars { get; } = [
    new ScalarItem {
      Id = Id("s1"), Grade = 'A', Name = "alpha", Note = null, Count = 1, MaybeCount = null, Big = 10_000_000_000, Small = 1, Tiny = 1,
      Price = 1.50m, Ratio = 0.5, Weight = 0.25f, Active = true, MaybeActive = null, Reference = Guid1, MaybeReference = null,
      When = _utc(1), MaybeWhen = null, At = new DateTimeOffset(_utc(1)), Day = new DateOnly(2026, 1, 1), Time = new TimeOnly(8, 0),
      Span = TimeSpan.FromHours(1), Kind = BaselineKind.Alpha, MaybeKind = null, RefId = Ref1, MaybeRefId = null,
      Units = 1,
    },
    new ScalarItem {
      Id = Id("s2"), Grade = 'B', Name = "beta", Note = "n2", Count = 2, MaybeCount = 20, Big = 20_000_000_000, Small = 2, Tiny = 2,
      Price = 2.50m, Ratio = 1.5, Weight = 1.25f, Active = false, MaybeActive = true, Reference = Guid2, MaybeReference = Guid2,
      When = _utc(2), MaybeWhen = _utc(2), At = new DateTimeOffset(_utc(2)), Day = new DateOnly(2026, 2, 1), Time = new TimeOnly(9, 0),
      Span = TimeSpan.FromHours(2), Kind = BaselineKind.Beta, MaybeKind = BaselineKind.Beta, RefId = Ref2, MaybeRefId = Ref2,
      Units = 2,
    },
    new ScalarItem {
      Id = Id("s3"), Grade = 'C', Name = "gamma", Note = "n3", Count = 3, MaybeCount = 30, Big = 30_000_000_000, Small = 3, Tiny = 3,
      Price = 3.50m, Ratio = 2.5, Weight = 2.25f, Active = true, MaybeActive = false, Reference = Guid3, MaybeReference = Guid3,
      When = _utc(3), MaybeWhen = _utc(3), At = new DateTimeOffset(_utc(3)), Day = new DateOnly(2026, 3, 1), Time = new TimeOnly(10, 0),
      Span = TimeSpan.FromHours(3), Kind = BaselineKind.Gamma, MaybeKind = BaselineKind.Gamma, RefId = Ref3, MaybeRefId = Ref3,
      Units = 3,
    },
    new ScalarItem {
      Id = Id("s4"), Grade = 'A', Name = "Alphabet", Note = "n4", Count = 4, MaybeCount = 40, Big = 40_000_000_000, Small = 4, Tiny = 4,
      Price = 4.50m, Ratio = 3.5, Weight = 3.25f, Active = false, MaybeActive = true, Reference = Guid1, MaybeReference = Guid1,
      When = _utc(4), MaybeWhen = _utc(4), At = new DateTimeOffset(_utc(4)), Day = new DateOnly(2026, 4, 1), Time = new TimeOnly(11, 0),
      Span = TimeSpan.FromHours(4), Kind = BaselineKind.Beta, MaybeKind = BaselineKind.Alpha, RefId = Ref1, MaybeRefId = Ref1,
      Units = 4,
    },
  ];

  /// <summary>A scalar row in the other tenant that matches most filters the tenant's rows do.</summary>
  public static ScalarItem OtherTenantScalar { get; } = Scalars[0] with { Id = Id("s1x") };

  /// <summary>The nested object and list rows.</summary>
  public static IReadOnlyList<ShapeItem> Shapes { get; } = [
    new ShapeItem {
      Id = Id("h1"), Name = "one", Address = new BaselineAddress { City = "Paris", Zip = 75 }, MaybeAddress = null,
      Tags = ["red", "blue"], Scores = [1, 5],
      Lines = [new BaselineLine { Sku = "x", Quantity = 1 }, new BaselineLine { Sku = "y", Quantity = 5 }],
    },
    new ShapeItem {
      Id = Id("h2"), Name = "two", Address = new BaselineAddress { City = "Berlin", Zip = 10 },
      MaybeAddress = new BaselineAddress { City = "Rome", Zip = 1 },
      Tags = ["blue"], Scores = [], Lines = [new BaselineLine { Sku = "x", Quantity = 9 }],
    },
    new ShapeItem {
      Id = Id("h3"), Name = "three", Address = new BaselineAddress { City = "Paris", Zip = 76 },
      MaybeAddress = new BaselineAddress { City = "Oslo", Zip = 2 },
      Tags = [], Scores = [7], Lines = [],
    },
  ];

  /// <summary>The dictionary rows.</summary>
  public static IReadOnlyList<DictionaryItem> Dictionaries { get; } = [
    new DictionaryItem { Id = Id("d1"), Name = "one", Attributes = new() { ["color"] = "red", ["size"] = "L" }, Counts = new() { ["a"] = 1 } },
    new DictionaryItem { Id = Id("d2"), Name = "two", Attributes = new() { ["color"] = "blue" }, Counts = new() { ["a"] = 5, ["b"] = 2 } },
    new DictionaryItem { Id = Id("d3"), Name = "three" },
  ];

  /// <summary>The polymorphic rows.</summary>
  public static IReadOnlyList<PolymorphicItem> Polymorphics { get; } = [
    new PolymorphicItem {
      Id = Id("p1"), Name = "one", Shape = new BaselineCircle { Label = "c", Radius = 2 },
      Shapes = [new BaselineCircle { Label = "c1", Radius = 1 }, new BaselineSquare { Label = "s3", Side = 3 }],
    },
    new PolymorphicItem { Id = Id("p2"), Name = "two", Shape = new BaselineSquare { Label = "s", Side = 4 }, Shapes = [] },
    new PolymorphicItem { Id = Id("p3"), Name = "three", Shape = null, Shapes = [new BaselineSquare { Label = "s5", Side = 5 }] },
  ];

  /// <summary>The vector rows.</summary>
  public static IReadOnlyList<VectorItem> Vectors { get; } = [
    new VectorItem { Id = Id("v1"), Name = "one", Embedding = [1f, 0f, 0f] },
    new VectorItem { Id = Id("v2"), Name = "two", Embedding = [0f, 1f, 0f] },
    new VectorItem { Id = Id("v3"), Name = "three", Embedding = null },
  ];

  /// <summary>The rows of the model whose promoted members are also kept in the document.</summary>
  /// <summary>The promoted-column row written through the store directly, not through an event.</summary>
  public static PhysicalExtractedItem StoreWritten => Extracted[2];

  public static IReadOnlyList<PhysicalExtractedItem> Extracted { get; } = [
    new PhysicalExtractedItem { Id = Id("e1"), Name = "one", Sku = "sku-1", Price = 10m, Stock = 5, Listed = _utc(1), Kind = BaselineKind.Alpha },
    new PhysicalExtractedItem { Id = Id("e2"), Name = "two", Sku = "sku-2", Price = 20m, Stock = 0, Listed = _utc(2), Kind = BaselineKind.Beta },
    new PhysicalExtractedItem { Id = Id("e3"), Name = "three", Sku = "other", Price = 30m, Stock = 9, Listed = _utc(3), Kind = BaselineKind.Gamma },
  ];

  /// <summary>The rows of the model whose promoted members are kept only in their columns.</summary>
  public static IReadOnlyList<PhysicalSplitItem> Split { get; } = [
    new PhysicalSplitItem { Id = Id("t1"), Name = "one", Sku = "sku-1", Price = 10m, Stock = 5, Listed = _utc(1), Kind = BaselineKind.Alpha },
    new PhysicalSplitItem { Id = Id("t2"), Name = "two", Sku = "sku-2", Price = 20m, Stock = 0, Listed = _utc(2), Kind = BaselineKind.Beta },
    new PhysicalSplitItem { Id = Id("t3"), Name = "three", Sku = "other", Price = 30m, Stock = 9, Listed = _utc(3), Kind = BaselineKind.Gamma },
  ];

  /// <summary>The protected rows.</summary>
  public static IReadOnlyList<ProtectedItem> Protected { get; } = [
    new ProtectedItem { Id = Id("r1"), Name = "one", Nickname = "ada", Secret = "secret-1", Email = "ada@example.com" },
    new ProtectedItem { Id = Id("r2"), Name = "two", Nickname = "bob", Secret = "secret-2", Email = "bob@example.com" },
  ];

  /// <summary>The transport tests' order rows.</summary>
  public static IReadOnlyList<OrderReadModel> Orders { get; } = [
    new OrderReadModel { Id = Id("o1"), CustomerName = "Ada", Status = "Open", TotalAmount = 10m, CreatedAt = _utc(1) },
    new OrderReadModel { Id = Id("o2"), CustomerName = "Bob", Status = "Shipped", TotalAmount = 25m, CreatedAt = _utc(2) },
    new OrderReadModel { Id = Id("o3"), CustomerName = "Cy", Status = "Open", TotalAmount = 40m, CreatedAt = _utc(3) },
  ];

  /// <summary>The transport tests' product rows.</summary>
  public static IReadOnlyList<ProductReadModel> Products { get; } = [
    new ProductReadModel { Id = Id("q1"), Name = "Anvil", Category = "tools", Price = 5m, StockCount = 3 },
    new ProductReadModel { Id = Id("q2"), Name = "Bolt", Category = "parts", Price = 1m, StockCount = 100 },
    new ProductReadModel { Id = Id("q3"), Name = "Clamp", Category = "tools", Price = 8m, StockCount = 0 },
  ];

  /// <summary>The sample's catalog rows; one is deleted.</summary>
  public static IReadOnlyList<ProductDto> Catalog { get; } = [
    new ProductDto { ProductId = Id("c1"), Name = "Widget", Price = 9.99m, CreatedAt = _utc(1), DeletedAt = null },
    new ProductDto { ProductId = Id("c2"), Name = "Gadget", Description = "shiny", Price = 19.99m, CreatedAt = _utc(2), DeletedAt = null },
    new ProductDto { ProductId = Id("c3"), Name = "Gizmo", Price = 4.99m, CreatedAt = _utc(3), UpdatedAt = _utc(4), DeletedAt = _utc(5) },
  ];

  /// <summary>The sample's inventory rows.</summary>
  public static IReadOnlyList<InventoryLevelDto> Inventory { get; } = [
    new InventoryLevelDto { ProductId = Id("i1"), Quantity = 10, Reserved = 2, Available = 8, LastUpdated = _utc(1) },
    new InventoryLevelDto { ProductId = Id("i2"), Quantity = 0, Reserved = 0, Available = 0, LastUpdated = _utc(2) },
    new InventoryLevelDto { ProductId = Id("i3"), Quantity = 5, Reserved = 5, Available = 0, LastUpdated = _utc(3) },
  ];

  /// <summary>
  /// Writes every row the way a service writes one: an event published as a caller in the row's tenant, applied by the
  /// perspective worker. The worker is the only writer of a promoted column and of a sealed member, and the tenant
  /// reaches the row's scope from the caller, so writing the rows any other way would not be the rows a service holds.
  /// The seed waits on the perspectives' applied signal until every row reads back.
  /// </summary>
  public static async Task WriteAsync(IServiceProvider services) {
    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var signaler = services.GetRequiredService<IPerspectiveSyncSignaler>();
    Type[] perspectives = [
      typeof(ScalarItemPerspective), typeof(ShapeItemPerspective), typeof(DictionaryItemPerspective),
      typeof(PolymorphicItemPerspective), typeof(VectorItemPerspective), typeof(PhysicalExtractedItemPerspective),
      typeof(PhysicalSplitItemPerspective), typeof(ProtectedItemPerspective), typeof(OrderReadModelPerspective),
      typeof(ProductReadModelPerspective), typeof(ProductDtoPerspective), typeof(InventoryLevelDtoPerspective),
    ];
    var subscriptions = perspectives.Select(p => signaler.Subscribe(p, _ => applied.TrySetResult())).ToList();
    try {
      await _publishAsync(services, BaselineHost.TENANT, [
        .. Scalars.Select(r => (IEvent)new ScalarItemSeeded(r.Id, r)),
        .. Shapes.Select(r => (IEvent)new ShapeItemSeeded(r.Id, r)),
        .. Dictionaries.Select(r => (IEvent)new DictionaryItemSeeded(r.Id, r)),
        .. Polymorphics.Select(r => (IEvent)new PolymorphicItemSeeded(r.Id, r)),
        .. Vectors.Select(r => (IEvent)new VectorItemSeeded(r.Id, r)),
        // One row of the promoted-column model is written straight through its store instead (below): a direct store
        // write fills the promoted columns as the perspective pipeline does, and the cases over them hold for both.
        .. Extracted.Where(r => r.Id != StoreWritten.Id).Select(r => (IEvent)new PhysicalExtractedItemSeeded(r.Id, r)),
        .. Split.Select(r => (IEvent)new PhysicalSplitItemSeeded(r.Id, r)),
        .. Protected.Select(r => (IEvent)new ProtectedItemOpened {
          Id = r.Id, Name = r.Name, Nickname = r.Nickname, Secret = r.Secret, Email = r.Email,
        }),
        .. Orders.Select(r => (IEvent)new OrderReadModelSeeded(r.Id, r)),
        .. Products.Select(r => (IEvent)new ProductReadModelSeeded(r.Id, r)),
        .. Catalog.Select(r => (IEvent)new ProductDtoSeeded(r.ProductId, r)),
        .. Inventory.Select(r => (IEvent)new InventoryLevelDtoSeeded(r.ProductId, r)),
      ]);
      await _publishAsync(services, BaselineHost.OTHER_TENANT, [new ScalarItemSeeded(OtherTenantScalar.Id, OtherTenantScalar)]);
      await using (var scope = services.CreateAsyncScope()) {
        await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<PhysicalExtractedItem>>()
          .UpsertAsync(StoreWritten.Id, StoreWritten, new PerspectiveScope { TenantId = BaselineHost.TENANT });
      }

      while (true) {
        var signal = applied.Task;
        if (await _allStoredAsync(services)) {
          return;
        }
        await signal;
        applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      }
    } finally {
      foreach (var subscription in subscriptions) {
        subscription.Dispose();
      }
    }
  }

  private static async Task _publishAsync(IServiceProvider services, string tenant, IEnumerable<IEvent> events) {
    var accessor = services.GetRequiredService<IScopeContextAccessor>();
    var previous = accessor.Current;
    accessor.Current = BaselineHost.CallerIn(tenant, shouldPropagate: true);
    try {
      var dispatcher = services.GetRequiredService<IDispatcher>();
      foreach (var @event in events) {
        await dispatcher.PublishAsync(@event);
      }
    } finally {
      accessor.Current = previous;
    }
  }

  private static async Task<bool> _allStoredAsync(IServiceProvider services) =>
    await _storedAsync(services, Scalars.Append(OtherTenantScalar), m => m.Id)
    && await _storedAsync(services, Shapes, m => m.Id)
    && await _storedAsync(services, Dictionaries, m => m.Id)
    && await _storedAsync(services, Polymorphics, m => m.Id)
    && await _storedAsync(services, Vectors, m => m.Id)
    && await _storedAsync(services, Extracted, m => m.Id)
    && await _storedAsync(services, Split, m => m.Id)
    && await _storedAsync(services, Protected, m => m.Id)
    && await _storedAsync(services, Orders, m => m.Id)
    && await _storedAsync(services, Products, m => m.Id)
    && await _storedAsync(services, Catalog, m => m.ProductId)
    && await _storedAsync(services, Inventory, m => m.ProductId);

  private static async Task<bool> _storedAsync<TModel>(IServiceProvider services, IEnumerable<TModel> rows, Func<TModel, Guid> id)
      where TModel : class {
    foreach (var row in rows) {
      await using var scope = services.CreateAsyncScope();
      if (await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<TModel>>().GetByStreamIdAsync(id(row)) is null) {
        return false;
      }
    }
    return true;
  }
}
