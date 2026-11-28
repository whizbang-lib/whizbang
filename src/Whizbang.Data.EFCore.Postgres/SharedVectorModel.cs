// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// One row of a shared vector field's vector table (#2629): the exact vector, keyed by the SHA-256 of its bits. Mapped
/// per field as a shared-type entity named after the table, so a search over a settled field can be driven by the
/// vector index built on it (<see cref="VectorSearchExtensions"/>).
/// </summary>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorSearchTests.cs</tests>
public sealed class SharedVectorRow {
  /// <summary>The SHA-256 of the vector's big-endian binary32 bits.</summary>
  public byte[] VectorHash { get; set; } = [];

  /// <summary>The vector.</summary>
  public Vector Vector { get; set; } = null!;
}

/// <summary>Maps a shared vector field's vector table, as the generated perspective configuration does (#2629).</summary>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorSearchTests.cs</tests>
public static class SharedVectorModel {
  /// <summary>Maps <paramref name="vectorTable"/> as a shared-type entity of that name.</summary>
  /// <param name="modelBuilder">The model being built.</param>
  /// <param name="vectorTable">The vector table, which names the entity.</param>
  /// <param name="dimensions">The field's dimensions.</param>
  public static void Map(ModelBuilder modelBuilder, string vectorTable, int dimensions) {
    ArgumentNullException.ThrowIfNull(modelBuilder);
    ArgumentException.ThrowIfNullOrEmpty(vectorTable);
    modelBuilder.SharedTypeEntity<SharedVectorRow>(vectorTable, entity => {
      entity.ToTable(vectorTable);
      entity.HasKey(v => v.VectorHash);
      entity.Property(v => v.VectorHash).HasColumnName("vector_hash").HasColumnType("bytea");
      entity.Property(v => v.Vector).HasColumnName("vector").HasColumnType($"vector({dimensions})");
    });
  }
}
