// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.Tests;

// Issue #2670: a perspective in a context of its own whose promoted fields are named by PostgreSQL reserved words,
// one per statement shape the schema writes a column into. See ReservedWordColumnsTests. No vector field: every
// generated perspective is configured into every context of this project, and most build theirs without pgvector;
// the vector index over a reserved-word column is locked by ReservedWordColumnGenerationTests and the Dapper reload.

/// <summary>A model whose every promoted column is a reserved word.</summary>
[PerspectiveIndex("Order", "Only")]
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public class KeywordColumnsModel {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid Id { get; set; }

  /// <summary>A plain column.</summary>
  [PhysicalField]
  public string? Only { get; set; }

  /// <summary>A column with a plain index.</summary>
  [PhysicalField]
  [Indexed]
  public int Order { get; set; }

  /// <summary>A text column with a declared length.</summary>
  [PhysicalField(MaxLength = 20)]
  public string? Default { get; set; }

  /// <summary>A text column with storage options and a size budget.</summary>
  [PhysicalField(Storage = ColumnStorage.External, MaxBytes = 4096)]
  public string? Check { get; set; }

  /// <summary>A text column matched by substring.</summary>
  [PhysicalField]
  [Indexed(IndexKinds.Substring)]
  public string? Group { get; set; }

  /// <summary>A text column searched.</summary>
  [PhysicalField]
  [Indexed(IndexKinds.Search)]
  public string? Limit { get; set; }

  /// <summary>A jsonb column with a containment index.</summary>
  [PhysicalField]
  [Indexed(IndexKinds.Containment)]
  public Dictionary<string, int>? Select { get; set; }
}

/// <summary>A Split model whose promoted columns are reserved words, read from the columns alone.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public class KeywordSplitModel {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid Id { get; set; }

  /// <summary>A text column.</summary>
  [PhysicalField]
  public string? Only { get; set; }

  /// <summary>A number column.</summary>
  [PhysicalField]
  public int Order { get; set; }
}

/// <summary>An event the keyword model applies.</summary>
public record KeywordColumnsNoted([property: StreamId] Guid Id) : IEvent;

/// <summary>Projects the keyword model.</summary>
[WhizbangPerspective("reserved-words")]
public class KeywordColumnsProjection : IPerspectiveFor<KeywordColumnsModel, KeywordColumnsNoted> {
  /// <inheritdoc />
  public KeywordColumnsModel Apply(KeywordColumnsModel currentData, KeywordColumnsNoted eventData) => currentData;
}

/// <summary>Projects the Split keyword model.</summary>
[WhizbangPerspective("reserved-words")]
public class KeywordSplitProjection : IPerspectiveFor<KeywordSplitModel, KeywordColumnsNoted> {
  /// <inheritdoc />
  public KeywordSplitModel Apply(KeywordSplitModel currentData, KeywordColumnsNoted eventData) => currentData;
}

/// <summary>The context that holds the keyword models and nothing else.</summary>
[WhizbangDbContext("reserved-words", Schema = "public")]
public partial class ReservedWordColumnsDbContext(DbContextOptions<ReservedWordColumnsDbContext> options) : DbContext(options) {
}
