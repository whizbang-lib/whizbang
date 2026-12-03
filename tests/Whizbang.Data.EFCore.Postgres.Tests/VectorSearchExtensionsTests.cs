// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Tests for VectorSearchExtensions providing pgvector similarity search operations.
/// These tests cover argument validation, distance calculators, and VectorSearchResult.
/// </summary>
/// <remarks>
/// Integration tests with real PostgreSQL and pgvector test the actual query translation.
/// See VectorSearchIntegrationTests for PostgreSQL integration tests.
/// These unit tests verify the API contracts and helper methods.
/// </remarks>
[Category("VectorSearch")]
[Category("Shard4")]
public class VectorSearchExtensionsTests {
  private readonly Uuid7IdProvider _idProvider = new();

  // ========================================
  // Test Model and Infrastructure
  // ========================================

  /// <summary>
  /// Test model representing a document with embedding for similarity search.
  /// </summary>
  public class EmbeddingTestModel {
    public string Name { get; init; } = string.Empty;
    public float[]? ContentEmbedding { get; init; }
    public float[]? TitleEmbedding { get; init; }
  }

  /// <summary>
  /// Model whose vector property is NON-nullable. A selector <c>m => m.RequiredEmbedding</c>
  /// against the <c>Func&lt;TModel, float[]?&gt;</c> parameter forces the C# compiler to insert a
  /// Convert (UnaryExpression) around the member access, exercising the UnaryExpression selector arm.
  /// </summary>
  public class NonNullableEmbeddingModel {
    public float[] RequiredEmbedding { get; init; } = [];
  }

  private sealed class VectorTestDbContext(DbContextOptions<VectorSearchExtensionsTests.VectorTestDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      base.OnModelCreating(modelBuilder);

      modelBuilder.Entity<PerspectiveRow<EmbeddingTestModel>>(entity => {
        entity.ToTable("wh_per_embedding_test_model");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        // System-time axis + row expiry as shadow properties, mirroring the generated
        // configuration so this fixture matches the schema the upsert writes.
        entity.Property<DateTime?>("sys_created_at").HasColumnName("sys_created_at");
        entity.Property<DateTime?>("sys_updated_at").HasColumnName("sys_updated_at");
        entity.Property(e => e.Version).HasColumnName("version");
        entity.OwnsOne(e => e.Data, data => data.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata).ToJson("metadata");
        entity.ComplexProperty(e => e.Scope).ToJson("scope");
      });
    }
  }

  private VectorTestDbContext _createInMemoryDbContext() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<VectorTestDbContext>()
        .UseInMemoryDatabase(databaseName: _idProvider.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
    return new VectorTestDbContext(options);
  }

  // ========================================
  // Category 1: VectorSearchResult Tests
  // ========================================

  /// <summary>
  /// Test 1: VectorSearchResult can be created with row, distance, and similarity.
  /// </summary>
  [Test]
  public async Task VectorSearchResult_Construction_SetsAllPropertiesAsync() {
    // Arrange
    _ = _createInMemoryDbContext();
    var testId = _idProvider.NewGuid();
    var model = new EmbeddingTestModel { Name = "Test" };
    var row = new PerspectiveRow<EmbeddingTestModel> {
      Id = testId,
      Data = model,
      Metadata = new PerspectiveMetadata { EventType = "Test", EventId = "1", Timestamp = DateTime.UtcNow },
      Scope = new PerspectiveScope(),
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      Version = 1
    };

    // Act
    var result = new VectorSearchResult<EmbeddingTestModel>(
        Row: row,
        Distance: 0.25,
        Similarity: 0.75
    );

    // Assert
    await Assert.That(result.Row).IsEqualTo(row);
    await Assert.That(result.Distance).IsEqualTo(0.25);
    await Assert.That(result.Similarity).IsEqualTo(0.75);
  }

  /// <summary>
  /// Test 2: VectorSearchResult uses value equality.
  /// </summary>
  [Test]
  public async Task VectorSearchResult_Equality_ComparesAllFieldsAsync() {
    // Arrange
    var row = new PerspectiveRow<EmbeddingTestModel> {
      Id = _idProvider.NewGuid(),
      Data = new EmbeddingTestModel { Name = "Test" },
      Metadata = new PerspectiveMetadata { EventType = "Test", EventId = "1", Timestamp = DateTime.UtcNow },
      Scope = new PerspectiveScope(),
      CreatedAt = DateTime.UtcNow,
      UpdatedAt = DateTime.UtcNow,
      Version = 1
    };

    // Act
    var result1 = new VectorSearchResult<EmbeddingTestModel>(row, 0.25, 0.75);
    var result2 = new VectorSearchResult<EmbeddingTestModel>(row, 0.25, 0.75);
    var result3 = new VectorSearchResult<EmbeddingTestModel>(row, 0.30, 0.70);

    // Assert
    await Assert.That(result1).IsEqualTo(result2);
    await Assert.That(result1).IsNotEqualTo(result3);
  }

  // ========================================
  // Category 2: Distance Calculator Tests
  // ========================================

  /// <summary>
  /// Test 3: CalculateCosineDistance returns 0 for identical vectors.
  /// </summary>
  [Test]
  public async Task CalculateCosineDistance_IdenticalVectors_ReturnsZeroAsync() {
    // Arrange
    var a = new float[] { 1.0f, 0.0f, 0.0f };
    var b = new float[] { 1.0f, 0.0f, 0.0f };

    // Act
    var distance = VectorSearchExtensions.CalculateCosineDistance(a, b);

    // Assert
    await Assert.That(distance).IsEqualTo(0.0).Within(0.0001);
  }

  /// <summary>
  /// Test 4: CalculateCosineDistance returns 1 for orthogonal vectors.
  /// </summary>
  [Test]
  public async Task CalculateCosineDistance_OrthogonalVectors_ReturnsOneAsync() {
    // Arrange
    var a = new float[] { 1.0f, 0.0f, 0.0f }; // X direction
    var b = new float[] { 0.0f, 1.0f, 0.0f }; // Y direction (orthogonal)

    // Act
    var distance = VectorSearchExtensions.CalculateCosineDistance(a, b);

    // Assert
    await Assert.That(distance).IsEqualTo(1.0).Within(0.0001);
  }

  /// <summary>
  /// Test 5: CalculateCosineDistance returns 2 for opposite vectors.
  /// </summary>
  [Test]
  public async Task CalculateCosineDistance_OppositeVectors_ReturnsTwoAsync() {
    // Arrange
    var a = new float[] { 1.0f, 0.0f, 0.0f };
    var b = new float[] { -1.0f, 0.0f, 0.0f }; // Opposite direction

    // Act
    var distance = VectorSearchExtensions.CalculateCosineDistance(a, b);

    // Assert
    await Assert.That(distance).IsEqualTo(2.0).Within(0.0001);
  }

  /// <summary>
  /// Test 6: CalculateL2Distance returns 0 for identical vectors.
  /// </summary>
  [Test]
  public async Task CalculateL2Distance_IdenticalVectors_ReturnsZeroAsync() {
    // Arrange
    var a = new float[] { 1.0f, 2.0f, 3.0f };
    var b = new float[] { 1.0f, 2.0f, 3.0f };

    // Act
    var distance = VectorSearchExtensions.CalculateL2Distance(a, b);

    // Assert
    await Assert.That(distance).IsEqualTo(0.0).Within(0.0001);
  }

  /// <summary>
  /// Test 7: CalculateL2Distance calculates correct Euclidean distance.
  /// </summary>
  [Test]
  public async Task CalculateL2Distance_DifferentVectors_CalculatesCorrectDistanceAsync() {
    // Arrange
    var a = new float[] { 0.0f, 0.0f, 0.0f }; // Origin
    var b = new float[] { 3.0f, 4.0f, 0.0f }; // 3-4-5 triangle

    // Act
    var distance = VectorSearchExtensions.CalculateL2Distance(a, b);

    // Assert - Distance should be 5 (3-4-5 right triangle)
    await Assert.That(distance).IsEqualTo(5.0).Within(0.0001);
  }

  /// <summary>
  /// Test 8: CalculateInnerProductDistance returns negative dot product.
  /// </summary>
  [Test]
  public async Task CalculateInnerProductDistance_CalculatesNegativeDotProductAsync() {
    // Arrange
    var a = new float[] { 1.0f, 2.0f, 3.0f };
    var b = new float[] { 4.0f, 5.0f, 6.0f };
    // Dot product = 1*4 + 2*5 + 3*6 = 4 + 10 + 18 = 32

    // Act
    var distance = VectorSearchExtensions.CalculateInnerProductDistance(a, b);

    // Assert - Should be negative dot product
    await Assert.That(distance).IsEqualTo(-32.0).Within(0.0001);
  }

  /// <summary>
  /// Test 9: Distance calculators return MaxValue for dimension mismatch.
  /// </summary>
  [Test]
  public async Task DistanceCalculators_DimensionMismatch_ReturnsMaxValueAsync() {
    // Arrange
    var a = new float[] { 1.0f, 2.0f };
    var b = new float[] { 1.0f, 2.0f, 3.0f };

    // Act & Assert
    await Assert.That(VectorSearchExtensions.CalculateCosineDistance(a, b)).IsEqualTo(double.MaxValue);
    await Assert.That(VectorSearchExtensions.CalculateL2Distance(a, b)).IsEqualTo(double.MaxValue);
    await Assert.That(VectorSearchExtensions.CalculateInnerProductDistance(a, b)).IsEqualTo(double.MaxValue);
  }

  /// <summary>
  /// Test 10: Distance calculators return MaxValue for empty vectors.
  /// </summary>
  [Test]
  public async Task DistanceCalculators_EmptyVectors_ReturnsMaxValueAsync() {
    // Arrange
    var a = Array.Empty<float>();
    var b = new float[] { 1.0f, 2.0f };

    // Act & Assert
    await Assert.That(VectorSearchExtensions.CalculateCosineDistance(a, b)).IsEqualTo(double.MaxValue);
    await Assert.That(VectorSearchExtensions.CalculateL2Distance(a, b)).IsEqualTo(double.MaxValue);
    await Assert.That(VectorSearchExtensions.CalculateInnerProductDistance(a, b)).IsEqualTo(double.MaxValue);
  }

  /// <summary>
  /// Test 11: Distance calculators throw on null arguments.
  /// </summary>
  [Test]
  public async Task DistanceCalculators_NullArguments_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var validVector = new float[] { 1.0f, 2.0f };

    // Act & Assert
    await Assert.That(() => VectorSearchExtensions.CalculateCosineDistance(null!, validVector))
        .Throws<ArgumentNullException>();
    await Assert.That(() => VectorSearchExtensions.CalculateCosineDistance(validVector, null!))
        .Throws<ArgumentNullException>();
    await Assert.That(() => VectorSearchExtensions.CalculateL2Distance(null!, validVector))
        .Throws<ArgumentNullException>();
    await Assert.That(() => VectorSearchExtensions.CalculateInnerProductDistance(null!, validVector))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 11b: CalculateCosineDistance returns MaxValue when magnitude is zero.
  /// </summary>
  [Test]
  public async Task CalculateCosineDistance_ZeroMagnitude_ReturnsMaxValueAsync() {
    // Arrange - Zero vector has zero magnitude
    var a = new float[] { 0.0f, 0.0f, 0.0f };
    var b = new float[] { 1.0f, 2.0f, 3.0f };

    // Act
    var distance = VectorSearchExtensions.CalculateCosineDistance(a, b);

    // Assert
    await Assert.That(distance).IsEqualTo(double.MaxValue);
  }

  // ========================================
  // Category 3: Extension Method Argument Validation
  // ========================================

  /// <summary>
  /// Test 12: OrderByCosineDistance throws on null vector selector.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_NullVectorSelector_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByCosineDistance((Expression<Func<EmbeddingTestModel, float[]?>>)null!, searchVector))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 13: OrderByCosineDistance throws on null search vector.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_NullSearchVector_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByCosineDistance(m => m.ContentEmbedding, (float[])null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 14: OrderByL2Distance throws on null arguments.
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_NullArguments_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByL2Distance((Expression<Func<EmbeddingTestModel, float[]?>>)null!, searchVector))
        .Throws<ArgumentNullException>();
    await Assert.That(() => query.OrderByL2Distance(m => m.ContentEmbedding, (float[])null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 15: OrderByInnerProductDistance throws on null arguments.
  /// </summary>
  [Test]
  public async Task OrderByInnerProductDistance_NullArguments_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByInnerProductDistance(null!, searchVector))
        .Throws<ArgumentNullException>();
    await Assert.That(() => query.OrderByInnerProductDistance(m => m.ContentEmbedding, null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 16: WithinCosineDistance throws on negative threshold.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_NegativeThreshold_ThrowsArgumentOutOfRangeExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinCosineDistance(m => m.ContentEmbedding, searchVector, threshold: -1.0))
        .Throws<ArgumentOutOfRangeException>();
  }

  /// <summary>
  /// Test 17: WithinL2Distance throws on negative threshold.
  /// </summary>
  [Test]
  public async Task WithinL2Distance_NegativeThreshold_ThrowsArgumentOutOfRangeExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinL2Distance(m => m.ContentEmbedding, searchVector, threshold: -0.1))
        .Throws<ArgumentOutOfRangeException>();
  }

  /// <summary>
  /// Test 18: WithCosineDistance throws on null arguments.
  /// </summary>
  [Test]
  public async Task WithCosineDistance_NullArguments_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithCosineDistance(null!, searchVector))
        .Throws<ArgumentNullException>();
    await Assert.That(() => query.WithCosineDistance(m => m.ContentEmbedding, null!))
        .Throws<ArgumentNullException>();
  }

  // ========================================
  // Category 4: Vector Selector Validation
  // ========================================

  /// <summary>
  /// Test 19: OrderByCosineDistance throws on invalid selector expression.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_InvalidSelector_ThrowsArgumentExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert - Lambda that isn't a property access should throw
    await Assert.That(() => query.OrderByCosineDistance(_ => new float[] { 1, 0, 0 }, searchVector))
        .Throws<ArgumentException>();
  }

  /// <summary>
  /// Test 20: OrderByCosineDistance column-comparison throws on invalid selector.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_ColumnComparison_InvalidSelector_ThrowsArgumentExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert - Non-property access should throw
    await Assert.That(() => query.OrderByCosineDistance(
        m => m.ContentEmbedding,
        m => new float[] { 1, 0, 0 })) // Invalid!
        .Throws<ArgumentException>();
  }

  // ========================================
  // Category 5: Column-Comparison Argument Validation
  // ========================================

  /// <summary>
  /// Test 21: OrderByCosineDistance column-comparison throws on null selectors.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_ColumnComparison_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByCosineDistance(
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        m => m.TitleEmbedding))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.OrderByCosineDistance(
        m => m.ContentEmbedding,
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 22: OrderByL2Distance column-comparison throws on null selectors.
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_ColumnComparison_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.OrderByL2Distance(
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        m => m.TitleEmbedding))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.OrderByL2Distance(
        m => m.ContentEmbedding,
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 23: WithinCosineDistance column-comparison throws on null selectors.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_ColumnComparison_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinCosineDistance(
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        m => m.TitleEmbedding,
        threshold: 0.5))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.WithinCosineDistance(
        m => m.ContentEmbedding,
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        threshold: 0.5))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 24: WithinCosineDistance column-comparison throws on negative threshold.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_ColumnComparison_NegativeThreshold_ThrowsArgumentOutOfRangeExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinCosineDistance(
        m => m.ContentEmbedding,
        m => m.TitleEmbedding,
        threshold: -0.5))
        .Throws<ArgumentOutOfRangeException>();
  }

  /// <summary>
  /// Test 25: WithinL2Distance column-comparison throws on null selectors.
  /// </summary>
  [Test]
  public async Task WithinL2Distance_ColumnComparison_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinL2Distance(
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        m => m.TitleEmbedding,
        threshold: 0.5))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.WithinL2Distance(
        m => m.ContentEmbedding,
        (Expression<Func<EmbeddingTestModel, float[]?>>)null!,
        threshold: 0.5))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 26: WithinL2Distance column-comparison throws on negative threshold.
  /// </summary>
  [Test]
  public async Task WithinL2Distance_ColumnComparison_NegativeThreshold_ThrowsArgumentOutOfRangeExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WithinL2Distance(
        m => m.ContentEmbedding,
        m => m.TitleEmbedding,
        threshold: -1.0))
        .Throws<ArgumentOutOfRangeException>();
  }

  // ========================================
  // Category 6: Generic Cross-Table Argument Validation
  // ========================================

  /// <summary>
  /// Test 27: Generic OrderByCosineDistance throws on null selectors.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_Generic_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>()
        .Select(r => new { Row = r, Other = r });

    // Act & Assert
    await Assert.That(() => query.OrderByCosineDistance(
        (Expression<Func<object, float[]?>>)null!,
        x => new float[] { 1, 0, 0 }))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.OrderByCosineDistance(
        x => new float[] { 1, 0, 0 },
        (Expression<Func<object, float[]?>>)null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 28: Generic OrderByL2Distance throws on null selectors.
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_Generic_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>()
        .Select(r => new { Row = r, Other = r });

    // Act & Assert
    await Assert.That(() => query.OrderByL2Distance(
        (Expression<Func<object, float[]?>>)null!,
        x => new float[] { 1, 0, 0 }))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.OrderByL2Distance(
        x => new float[] { 1, 0, 0 },
        (Expression<Func<object, float[]?>>)null!))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 29: Generic WithinCosineDistance throws on null selectors.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_Generic_NullSelectors_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>()
        .Select(r => new { Row = r, Other = r });

    // Act & Assert
    await Assert.That(() => query.WithinCosineDistance(
        (Expression<Func<object, float[]?>>)null!,
        x => new float[] { 1, 0, 0 },
        threshold: 0.5))
        .Throws<ArgumentNullException>();

    await Assert.That(() => query.WithinCosineDistance(
        x => new float[] { 1, 0, 0 },
        (Expression<Func<object, float[]?>>)null!,
        threshold: 0.5))
        .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// Test 30: Generic WithinCosineDistance throws on negative threshold.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_Generic_NegativeThreshold_ThrowsArgumentOutOfRangeExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>()
        .Select(r => new { Row = r, Other = r });

    // Act & Assert
    await Assert.That(() => query.WithinCosineDistance(
        x => new float[] { 1, 0, 0 },
        x => new float[] { 0, 1, 0 },
        threshold: -0.1))
        .Throws<ArgumentOutOfRangeException>();
  }

  // ========================================
  // Category 7: Expression Tree Building Verification
  // ========================================

  /// <summary>
  /// Test 31: OrderByCosineDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act - Should not throw (expression tree building works)
    var orderedQuery = query.OrderByCosineDistance(m => m.ContentEmbedding, searchVector);

    // Assert - Query was built successfully (IOrderedQueryable returned)
    await Assert.That(orderedQuery).IsNotNull();
    await Assert.That(orderedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 32: OrderByL2Distance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var orderedQuery = query.OrderByL2Distance(m => m.ContentEmbedding, searchVector);

    // Assert
    await Assert.That(orderedQuery).IsNotNull();
    await Assert.That(orderedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 33: OrderByInnerProductDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task OrderByInnerProductDistance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var orderedQuery = query.OrderByInnerProductDistance(m => m.ContentEmbedding, searchVector);

    // Assert
    await Assert.That(orderedQuery).IsNotNull();
    await Assert.That(orderedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 34: WithinCosineDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var filteredQuery = query.WithinCosineDistance(m => m.ContentEmbedding, searchVector, 0.5);

    // Assert
    await Assert.That(filteredQuery).IsNotNull();
    await Assert.That(filteredQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 35: WithinL2Distance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task WithinL2Distance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var filteredQuery = query.WithinL2Distance(m => m.ContentEmbedding, searchVector, 5.0);

    // Assert
    await Assert.That(filteredQuery).IsNotNull();
    await Assert.That(filteredQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 36: WithCosineDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task WithCosineDistance_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var projectedQuery = query.WithCosineDistance(m => m.ContentEmbedding, searchVector);

    // Assert
    await Assert.That(projectedQuery).IsNotNull();
    await Assert.That(projectedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 37: Column-comparison OrderByCosineDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_ColumnComparison_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var orderedQuery = query.OrderByCosineDistance(m => m.ContentEmbedding, m => m.TitleEmbedding);

    // Assert
    await Assert.That(orderedQuery).IsNotNull();
    await Assert.That(orderedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 38: Column-comparison OrderByL2Distance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_ColumnComparison_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var orderedQuery = query.OrderByL2Distance(m => m.ContentEmbedding, m => m.TitleEmbedding);

    // Assert
    await Assert.That(orderedQuery).IsNotNull();
    await Assert.That(orderedQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 39: Column-comparison WithinCosineDistance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_ColumnComparison_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var filteredQuery = query.WithinCosineDistance(m => m.ContentEmbedding, m => m.TitleEmbedding, 0.5);

    // Assert
    await Assert.That(filteredQuery).IsNotNull();
    await Assert.That(filteredQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 40: Column-comparison WithinL2Distance builds valid expression tree.
  /// </summary>
  [Test]
  public async Task WithinL2Distance_ColumnComparison_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var filteredQuery = query.WithinL2Distance(m => m.ContentEmbedding, m => m.TitleEmbedding, 5.0);

    // Assert
    await Assert.That(filteredQuery).IsNotNull();
    await Assert.That(filteredQuery.Expression).IsNotNull();
  }

  // ========================================
  // Category 8: WhereHasVector
  // ========================================

  /// <summary>
  /// Test 41: WhereHasVector builds a valid IS NOT NULL filter expression via
  /// _buildEfPropertyAccessForNullCheck (EF.Property&lt;object?&gt; shadow access).
  /// </summary>
  [Test]
  public async Task WhereHasVector_BuildsValidExpressionTreeAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act
    var filteredQuery = query.WhereHasVector(m => m.ContentEmbedding);

    // Assert
    await Assert.That(filteredQuery).IsNotNull();
    await Assert.That(filteredQuery.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 42: WhereHasVector throws on a null selector.
  /// </summary>
  [Test]
  public async Task WhereHasVector_NullSelector_ThrowsArgumentNullExceptionAsync() {
    // Arrange
    var context = _createInMemoryDbContext();
    var query = context.Set<PerspectiveRow<EmbeddingTestModel>>().AsQueryable();

    // Act & Assert
    await Assert.That(() => query.WhereHasVector((Expression<Func<EmbeddingTestModel, float[]?>>)null!))
        .Throws<ArgumentNullException>();
  }

  // ========================================
  // Category 9: Generic Cross-Table Build (non-null path)
  // ========================================

  /// <summary>
  /// Test 43: Generic (cross-table) OrderByCosineDistance builds a valid expression tree from a
  /// joined/projected queryable — exercising _buildCrossTableDistanceExpression + _extractPropertyPath.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_Generic_BuildsValidExpressionTreeAsync() {
    // Arrange — an anonymous-projected queryable so the T-based generic overload is selected.
    var query = Enumerable.Empty<PerspectiveRow<EmbeddingTestModel>>()
        .AsQueryable()
        .Select(r => new JoinRow { Row = r });

    // Act — both selectors navigate .Row.Data.<vector>, hitting the Data-skip path in _extractPropertyPath.
    var ordered = query.OrderByCosineDistance(
        x => x.Row.Data.ContentEmbedding,
        x => x.Row.Data.TitleEmbedding);

    // Assert
    await Assert.That(ordered).IsNotNull();
    await Assert.That(ordered.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 44: Generic (cross-table) OrderByL2Distance builds a valid expression tree — covers the
  /// generic L2 build path (query.OrderBy on the cross-table distance expression).
  /// </summary>
  [Test]
  public async Task OrderByL2Distance_Generic_BuildsValidExpressionTreeAsync() {
    // Arrange
    var query = Enumerable.Empty<PerspectiveRow<EmbeddingTestModel>>()
        .AsQueryable()
        .Select(r => new JoinRow { Row = r });

    // Act
    var ordered = query.OrderByL2Distance(
        x => x.Row.Data.ContentEmbedding,
        x => x.Row.Data.TitleEmbedding);

    // Assert
    await Assert.That(ordered).IsNotNull();
    await Assert.That(ordered.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 45: Generic (cross-table) WithinCosineDistance builds a valid filter expression tree.
  /// </summary>
  [Test]
  public async Task WithinCosineDistance_Generic_BuildsValidExpressionTreeAsync() {
    // Arrange
    var query = Enumerable.Empty<PerspectiveRow<EmbeddingTestModel>>()
        .AsQueryable()
        .Select(r => new JoinRow { Row = r });

    // Act
    var filtered = query.WithinCosineDistance(
        x => x.Row.Data.ContentEmbedding,
        x => x.Row.Data.TitleEmbedding,
        threshold: 0.5);

    // Assert
    await Assert.That(filtered).IsNotNull();
    await Assert.That(filtered.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 46: Generic cross-table selector that is NOT a property path throws ArgumentException —
  /// the members.Count == 0 guard in _extractPropertyPath.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_Generic_NonPropertySelector_ThrowsArgumentExceptionAsync() {
    // Arrange
    var query = Enumerable.Empty<PerspectiveRow<EmbeddingTestModel>>()
        .AsQueryable()
        .Select(r => new JoinRow { Row = r });

    // Act & Assert — a constructed array (not a member path) trips the empty-members guard.
    await Assert.That(() => query.OrderByCosineDistance(
        x => new float[] { 1, 0, 0 },
        x => x.Row.Data.TitleEmbedding))
        .Throws<ArgumentException>();
  }

  // ========================================
  // Category 10: UnaryExpression selector unwrapping
  // ========================================

  /// <summary>
  /// Test 47: A selector containing an explicit numeric-array element access built through a
  /// boxing/casting projection produces a UnaryExpression (Convert) node in the constant-vector
  /// overload, exercising the UnaryExpression arm of _getPropertyNameFromSelector.
  /// </summary>
  /// <remarks>
  /// The Convert node is produced by projecting through <c>object</c> and casting back, which the C#
  /// compiler cannot fold away for the array element type.
  /// </remarks>
  [Test]
  public async Task OrderByCosineDistance_ConvertingSelector_UnwrapsUnaryExpressionAsync() {
    // Arrange — an explicit Convert of the member forces a UnaryExpression wrapper.
    var query = Enumerable.Empty<PerspectiveRow<NonNullableEmbeddingModel>>().AsQueryable();
    var searchVector = new float[] { 1.0f, 0.0f, 0.0f };
    var param = Expression.Parameter(typeof(NonNullableEmbeddingModel), "m");
    var selector = Expression.Lambda<Func<NonNullableEmbeddingModel, float[]?>>(
        Expression.Convert(
            Expression.Property(param, nameof(NonNullableEmbeddingModel.RequiredEmbedding)),
            typeof(float[])),
        param);

    // Act — the selector's Convert must be unwrapped to the underlying member "RequiredEmbedding".
    var ordered = query.OrderByCosineDistance(selector, searchVector);

    // Assert
    await Assert.That(ordered).IsNotNull();
    await Assert.That(ordered.Expression).IsNotNull();
  }

  /// <summary>
  /// Test 48: Generic cross-table selector wrapped in a Convert node is unwrapped by the
  /// UnaryExpression branch of _extractPropertyPath.
  /// </summary>
  [Test]
  public async Task OrderByCosineDistance_Generic_ConvertingSelector_UnwrapsUnaryAsync() {
    // Arrange
    var query = Enumerable.Empty<PerspectiveRow<EmbeddingTestModel>>()
        .AsQueryable()
        .Select(r => new JoinRow { Row = r });

    var param = Expression.Parameter(typeof(JoinRow), "x");
    // x.Row.Data.ContentEmbedding wrapped in an explicit Convert to float[].
    var memberAccess = Expression.Property(
        Expression.Property(
            Expression.Property(param, nameof(JoinRow.Row)),
            nameof(PerspectiveRow<>.Data)),
        nameof(EmbeddingTestModel.ContentEmbedding));
    var convertingSelector = Expression.Lambda<Func<JoinRow, float[]?>>(
        Expression.Convert(memberAccess, typeof(float[])), param);

    // Act — Convert around the property path must be unwrapped in _extractPropertyPath.
    var ordered = query.OrderByCosineDistance(
        convertingSelector,
        x => x.Row.Data.TitleEmbedding);

    // Assert
    await Assert.That(ordered).IsNotNull();
    await Assert.That(ordered.Expression).IsNotNull();
  }

  // ========================================
  // Shadow-property naming
  // ========================================

  /// <summary>
  /// A vector search reads its shadow property BY NAME, and that name is derived here while
  /// EFCorePerspectiveConfigurationGenerator derives it independently for the column. The two
  /// disagreeing does not return wrong rows, it throws "property not found" at query time, so the
  /// rule is worth pinning character by character rather than only through a query that happens to
  /// use a one-word property. The empty input is included because the conversion has to answer
  /// something for it: returning the input unchanged is what keeps a caller from an index-out-of-
  /// range on the first character.
  /// </summary>
  [Test]
  [Arguments("Embeddings", "embeddings")]
  [Arguments("ContentEmbedding", "content_embedding")]
  [Arguments("TitleEmbedding", "title_embedding")]
  [Arguments("A", "a")]
  [Arguments("titleEmbedding", "title_embedding")]
  [Arguments("Embedding2D", "embedding2_d")]
  [Arguments("", "")]
  public async Task ToSnakeCase_MapsAPropertyNameOntoTheGeneratedShadowColumnNameAsync(
      string input, string expected) {
    await Assert.That(VectorSearchExtensions.ToSnakeCase(input)).IsEqualTo(expected);
  }

  /// <summary>Projection shape used to select the generic cross-table overloads.</summary>
  private sealed class JoinRow {
    public PerspectiveRow<EmbeddingTestModel> Row { get; init; } = null!;
  }
}
