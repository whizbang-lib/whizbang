// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#nullable disable
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Test model for InMemoryDriverExtensions tests.
/// </summary>
[Category("Shard1")]
public class InMemoryTestModel {
  public string Value { get; set; } = string.Empty;
}

/// <summary>
/// Test DbContext with ConfigurePerspectiveRow for auto-discovery.
/// </summary>
public class InMemoryTestDbContext(DbContextOptions<InMemoryTestDbContext> options) : DbContext(options) {
  protected override void OnModelCreating(ModelBuilder modelBuilder) {
    // This call will be discovered by EFCoreServiceRegistrationGenerator
    modelBuilder.Entity<PerspectiveRow<InMemoryTestModel>>(entity => entity.HasKey(e => e.Id));
  }
}

/// <summary>
/// Tests for InMemoryDriverExtensions (.InMemory property).
/// Verifies driver registration, service configuration, and error handling.
/// Target: 100% branch coverage.
/// </summary>
[Category("Shard2")]
public class InMemoryDriverExtensionsTests {
  [Test]
  public async Task InMemory_WithValidEFCoreSelector_ReturnsWhizbangPerspectiveBuilderAsync() {
    // Arrange
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InMemoryTestDbContext>(options =>
        options.UseInMemoryDatabase("TestDb").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var builder = new WhizbangPerspectiveBuilder(services);
    var selector = builder.WithEFCore<InMemoryTestDbContext>();

    // Act
    var result = selector.WithDriver.InMemory;

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result).IsTypeOf<WhizbangPerspectiveBuilder>();
  }

  [Test]
  public async Task InMemory_ReturnedBuilder_HasSameServicesAsync() {
    // Arrange
    var services = new ServiceCollection();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<InMemoryTestDbContext>(options =>
        options.UseInMemoryDatabase("TestDb").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    var builder = new WhizbangPerspectiveBuilder(services);
    var selector = builder.WithEFCore<InMemoryTestDbContext>();

    // Act
    var result = selector.WithDriver.InMemory;

    // Assert
    await Assert.That(result.Services).IsSameReferenceAs(services);
  }

  [Test]
  public async Task InMemory_WithNonEFCoreDriverOptions_ThrowsInvalidOperationExceptionAsync() {
    // Arrange - create a fake IDriverOptions that isn't EFCoreDriverSelector
    var services = new ServiceCollection();
    IDriverOptions fakeOptions = new FakeDriverOptions(services);

    // Act & Assert
    var exception = await Assert.That(() => fakeOptions.InMemory)
        .Throws<InvalidOperationException>();

    await Assert.That(exception.Message).Contains("InMemory driver can only be used with EF Core storage");
    await Assert.That(exception.Message).Contains("Call .WithEFCore<TDbContext>() before .WithDriver.InMemory");
  }

  [Test]
  public async Task InMemoryPerspectiveConfiguration_ConfigureRow_RemapsPerspectiveRowWithoutToJsonAsync() {
    var modelBuilder = new ModelBuilder();
    Whizbang.Data.EFCore.Postgres.Perspectives.InMemoryPerspectiveConfiguration.ConfigureRow<InMemoryTestModel>(modelBuilder);
    var entityType = modelBuilder.Model.FindEntityType(typeof(PerspectiveRow<InMemoryTestModel>));

    await Assert.That(entityType).IsNotNull();
    await Assert.That(entityType!.FindNavigation(nameof(PerspectiveRow<InMemoryTestModel>.Data))).IsNotNull();
    await Assert.That(entityType.FindNavigation(nameof(PerspectiveRow<InMemoryTestModel>.Metadata))).IsNotNull();
  }

  /// <summary>
  /// Fake implementation of IDriverOptions for testing error handling.
  /// </summary>
  private sealed class FakeDriverOptions(IServiceCollection services) : IDriverOptions {
    public IServiceCollection Services { get; } = services;
  }
}
