// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Marks a float[] property as a vector column for similarity search using pgvector.
/// Enables efficient nearest-neighbor queries using various distance metrics.
/// </summary>
/// <remarks>
/// <para>
/// Requires the pgvector extension in PostgreSQL. The property must be <c>float[]</c> or <c>float[]?</c>.
/// Vector fields are always stored as physical columns (implicit <see cref="PhysicalFieldAttribute"/>).
/// </para>
/// <para>
/// On an event's property it marks a vector of the stored event body instead (#2625): besides <c>float[]</c> and
/// <c>IReadOnlyList&lt;float&gt;</c>, which are vectors there unmarked, a <c>List&lt;float&gt;</c> or a
/// <c>ReadOnlyMemory&lt;float&gt;</c> marked with it is stored packed binary32. No pgvector package is needed for that.
/// </para>
/// <para>
/// For optimal performance with large datasets, enable indexing with either IVFFlat or HNSW.
/// HNSW provides better recall but uses more memory; IVFFlat is faster to build.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields</docs>
/// <docs>data/event-store#packed-vectors</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/VectorFieldAttributeTests.cs</tests>
/// <example>
/// <code>
/// [PerspectiveStorage(FieldStorageMode.Split)]
/// public record ProductSearchDto {
///   [StreamId]
///   public Guid ProductId { get; init; }
///
///   // OpenAI embeddings (1536 dimensions)
///   [VectorField(1536)]
///   [Indexed]
///   public float[]? ContentEmbedding { get; init; }
///
///   // With custom settings
///   [VectorField(768, DistanceMetric = VectorDistanceMetric.Cosine, IndexType = VectorIndexType.HNSW)]
///   [Indexed]
///   public float[]? TitleEmbedding { get; init; }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class VectorFieldAttribute(int dimensions) : Attribute {
  /// <summary>
  /// The number of dimensions in the vector (e.g., 1536 for OpenAI text-embedding-ada-002).
  /// Must be a positive integer.
  /// </summary>
  public int Dimensions { get; } = dimensions >= 1 ? dimensions : throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Dimensions must be at least 1");

  /// <summary>
  /// The distance metric for similarity queries. Defaults to <see cref="VectorDistanceMetric.Cosine"/>.
  /// </summary>
  public VectorDistanceMetric DistanceMetric { get; init; } = VectorDistanceMetric.Cosine;

  /// <summary>
  /// The index algorithm to use when the field is marked <c>[Indexed]</c>.
  /// Defaults to <see cref="VectorIndexType.IVFFlat"/>.
  /// </summary>
  public VectorIndexType IndexType { get; init; } = VectorIndexType.IVFFlat;

  /// <summary>
  /// Number of lists for IVFFlat index. Higher values = faster queries, more memory.
  /// Defaults to 100. Only applicable when <see cref="IndexType"/> is <see cref="VectorIndexType.IVFFlat"/>.
  /// Recommended: sqrt(number of rows) for small datasets, number of rows / 1000 for large datasets.
  /// </summary>
  public int IndexLists { get; init; } = 100;

  /// <summary>
  /// Optional custom column name. Defaults to snake_case of property name.
  /// </summary>
  public string? ColumnName { get; init; }

  /// <summary>
  /// Store each exact vector once (#2629). Off by default: a field without it keeps its vector in the row.
  /// </summary>
  /// <remarks>
  /// <para>
  /// When set, the read model's rows hold a reference (the SHA-256 of the vector's binary32 bits) and the vector lives
  /// once in a vector table beside the perspective table, <c>&lt;table&gt;__&lt;column&gt;_vectors</c>. Rows with the same
  /// vector share one copy, so a read model whose rows repeat vectors stores a fraction of today's vector bytes. The
  /// key is the exact bits, never the text the vector was computed from: the same text can have more than one vector.
  /// </para>
  /// <para>
  /// The cost is a join: a read of the vector, a hydration and a vector search read it through the table's read view,
  /// and a declared vector index (<c>[Indexed]</c>) is built on the vector table. Vectors no row references any more
  /// are reclaimed by a maintenance sweep. Turning it on or off for a field that already has rows converts them.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/VectorFieldAttributeTests.cs:Shared_IsOffUnlessDeclaredAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/SharedVectorFieldGenerationTests.cs:Dapper_AFieldWithoutShared_GeneratesExactlyTodaysSchemaAsync</tests>
  public bool Shared { get; init; }
}
