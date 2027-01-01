// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Sample perspective model for testing infrastructure registration.
/// </summary>
[Category("Shard2")]
public class SamplePerspectiveModel {
  public required Guid Id { get; init; }
  public required string Name { get; init; }
  public long Version { get; set; }
  public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Test DbContext for EFCoreInfrastructureRegistration tests.
/// </summary>
public class InfraTestDbContext(DbContextOptions<InfraTestDbContext> options) : DbContext(options) {
}

/// <summary>
/// Tests for EFCoreInfrastructureRegistration (RegisterPerspectiveModel).
/// Verifies service registration for IPerspectiveStore and ILensQuery.
/// Target: 100% branch coverage.
/// </summary>
[Category("Shard4")]
public class EFCoreInfrastructureRegistrationTests {
  /// <summary>
  /// Registers the scope dependencies required by EFCorePostgresLensQuery constructors.
  /// </summary>
  private static void _registerScopeDeps(IServiceCollection services) {
    services.AddSingleton<IScopeContextAccessor>(NullScopeContextAccessor.Instance);
    services.AddSingleton<IOptions<WhizbangCoreOptions>>(GlobalScopeOptions.Instance);
  }

  /// <summary>
  /// The no-op accessor reports no initiating context, which is what makes it safe to register when a
  /// lens query is built without scope support: anything reading the accessor sees "none", not a stale one.
  /// </summary>
  [Test]
  public async Task NullScopeContextAccessor_ReportsNoInitiatingContextAsync() {
    IScopeContextAccessor accessor = NullScopeContextAccessor.Instance;

    await Assert.That(accessor.InitiatingContext).IsNull();
  }

  [Test]
  public async Task RegisterPerspectiveModel_RegistersIPerspectiveStoreAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();

    // Act
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(SamplePerspectiveModel),
      "sample_perspective",
      upsertStrategy);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var store = serviceProvider.GetService<IPerspectiveStore<SamplePerspectiveModel>>();
    await Assert.That(store).IsNotNull();
  }

  [Test]
  public async Task RegisterPerspectiveModel_RegistersILensQueryAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();

    // Act
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(SamplePerspectiveModel),
      "sample_perspective",
      upsertStrategy);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var query = serviceProvider.GetService<ILensQuery<SamplePerspectiveModel>>();
    await Assert.That(query).IsNotNull();
  }

  [Test]
  public async Task RegisterPerspectiveModel_WithMultipleModels_RegistersBothAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();

    // Act - Register two different models
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(SamplePerspectiveModel),
      "sample_perspective",
      upsertStrategy);

    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(OrderPerspective),
      "order_perspective",
      upsertStrategy);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var store1 = serviceProvider.GetService<IPerspectiveStore<SamplePerspectiveModel>>();
    var store2 = serviceProvider.GetService<IPerspectiveStore<OrderPerspective>>();

    await Assert.That(store1).IsNotNull();
    await Assert.That(store2).IsNotNull();
  }

  [Test]
  public async Task RegisterPerspectiveModel_CreatesCorrectStoreTypeAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();

    // Act
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(SamplePerspectiveModel),
      "sample_perspective",
      upsertStrategy);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var store = serviceProvider.GetService<IPerspectiveStore<SamplePerspectiveModel>>();

    await Assert.That(store).IsAssignableTo<EFCorePostgresPerspectiveStore<SamplePerspectiveModel>>();
  }

  [Test]
  public async Task RegisterPerspectiveModel_CreatesCorrectQueryTypeAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();

    // Act
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services,
      typeof(InfraTestDbContext),
      typeof(SamplePerspectiveModel),
      "sample_perspective",
      upsertStrategy);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var query = serviceProvider.GetService<ILensQuery<SamplePerspectiveModel>>();

    await Assert.That(query).IsAssignableTo<EFCorePostgresLensQuery<SamplePerspectiveModel>>();
  }

  #region Multi-Generic ILensQuery Registration Tests

  /// <summary>
  /// Test model for multi-generic registration tests.
  /// </summary>
  public class CustomerModel {
    public required Guid Id { get; init; }
    public required string Name { get; init; }
  }

  /// <summary>
  /// Test model for multi-generic registration tests.
  /// </summary>
  public class ProductModel {
    public required Guid Id { get; init; }
    public required string Sku { get; init; }
    public required decimal Price { get; init; }
  }

  [Test]
  public async Task RegisterMultiLensQuery_TwoGeneric_RegistersILensQueryAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    // Act
    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services,
      tableNames);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var query = serviceProvider.GetService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();
    await Assert.That(query).IsNotNull();
  }

  [Test]
  public async Task RegisterMultiLensQuery_TwoGeneric_IsTransient_ReturnsDifferentInstancesAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services,
      tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query1 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();
    var query2 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();

    // Assert - Transient means different instances each time
    await Assert.That(query1).IsNotSameReferenceAs(query2);
  }

  [Test]
  public async Task RegisterMultiLensQuery_TwoGeneric_CreatesCorrectTypeAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services,
      tableNames);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var query = serviceProvider.GetService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();

    await Assert.That(query).IsAssignableTo<EFCorePostgresLensQuery<SamplePerspectiveModel, CustomerModel>>();
  }

  [Test]
  public async Task RegisterMultiLensQuery_ThreeGeneric_RegistersILensQueryAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" },
      { typeof(ProductModel), "product_perspective" }
    };

    // Act
    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel, ProductModel>(
      services,
      tableNames);

    // Assert
    var serviceProvider = services.BuildServiceProvider();
    var query = serviceProvider.GetService<ILensQuery<SamplePerspectiveModel, CustomerModel, ProductModel>>();
    await Assert.That(query).IsNotNull();
  }

  [Test]
  public async Task RegisterMultiLensQuery_ThreeGeneric_IsTransient_ReturnsDifferentInstancesAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" },
      { typeof(ProductModel), "product_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel, ProductModel>(
      services,
      tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query1 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel, ProductModel>>();
    var query2 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel, ProductModel>>();

    // Assert - Transient means different instances each time
    await Assert.That(query1).IsNotSameReferenceAs(query2);
  }

  [Test]
  public async Task RegisterMultiLensQuery_TwoGeneric_EachInstanceGetsDifferentDbContextAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services,
      tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act - resolve two instances
    var query1 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();
    var query2 = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();

    // Assert - use reflection to verify different DbContext instances
    // This is critical for HotChocolate parallel resolver safety
    var context1 = ((EFCorePostgresLensQuery<SamplePerspectiveModel, CustomerModel>)query1).Context;
    var context2 = ((EFCorePostgresLensQuery<SamplePerspectiveModel, CustomerModel>)query2).Context;

    await Assert.That(context1).IsNotNull();
    await Assert.That(context2).IsNotNull();
    await Assert.That(context1).IsNotSameReferenceAs(context2);
  }

  [Test]
  public async Task RegisterMultiLensQuery_WithNullServices_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    // Act & Assert
    await Assert.That(() =>
        EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
          null!,
          tableNames))
        .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task RegisterMultiLensQuery_WithNullTableNames_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var services = new ServiceCollection();

    // Act & Assert
    await Assert.That(() =>
        EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
          services,
          null!))
        .Throws<ArgumentNullException>();
  }

  #endregion

  #region Scope API DI Resolution Tests

  [Test]
  public async Task RegisterPerspectiveModel_ResolvedQuery_HasScopeMethodAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(InfraTestDbContext), typeof(SamplePerspectiveModel), "sample_perspective", upsertStrategy);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel>>();
    var scopedAccess = query.Scope(QueryScope.Global);

    // Assert — Global scope returns without throwing
    await Assert.That(scopedAccess).IsNotNull();
  }

  [Test]
  public async Task RegisterPerspectiveModel_ResolvedQuery_DefaultScope_WorksAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var upsertStrategy = new InMemoryUpsertStrategy();
    EFCoreInfrastructureRegistration.RegisterPerspectiveModel(
      services, typeof(InfraTestDbContext), typeof(SamplePerspectiveModel), "sample_perspective", upsertStrategy);

    var serviceProvider = services.BuildServiceProvider();

    // Act — DefaultScope uses Global (from NullScopeContextAccessor defaults)
    var query = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel>>();
    var defaultAccess = query.DefaultScope;

    // Assert
    await Assert.That(defaultAccess).IsNotNull();
  }

  [Test]
  public async Task RegisterMultiLensQuery_ResolvedQuery_HasScopeMethodAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services, tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();
    var scopedAccess = query.Scope(QueryScope.Global);

    // Assert
    await Assert.That(scopedAccess).IsNotNull();
  }

  [Test]
  public async Task RegisterMultiLensQuery_ResolvedQuery_DefaultScope_WorksAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel>(
      services, tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel>>();
    var defaultAccess = query.DefaultScope;

    // Assert
    await Assert.That(defaultAccess).IsNotNull();
  }

  [Test]
  public async Task RegisterMultiLensQuery_ThreeGeneric_ResolvedQuery_HasScopeMethodAsync() {
    // Arrange
    var services = new ServiceCollection();
    _registerScopeDeps(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContextFactory<InfraTestDbContext>(options =>
      options.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var tableNames = new Dictionary<Type, string> {
      { typeof(SamplePerspectiveModel), "sample_perspective" },
      { typeof(CustomerModel), "customer_perspective" },
      { typeof(ProductModel), "product_perspective" }
    };

    EFCoreInfrastructureRegistration.RegisterMultiLensQuery<InfraTestDbContext, SamplePerspectiveModel, CustomerModel, ProductModel>(
      services, tableNames);

    var serviceProvider = services.BuildServiceProvider();

    // Act
    var query = serviceProvider.GetRequiredService<ILensQuery<SamplePerspectiveModel, CustomerModel, ProductModel>>();
    var scopedAccess = query.Scope(QueryScope.Global);

    // Assert
    await Assert.That(scopedAccess).IsNotNull();
  }

  #endregion
}
