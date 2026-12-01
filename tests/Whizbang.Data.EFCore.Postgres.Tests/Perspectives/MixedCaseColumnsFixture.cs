// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.Tests;

// Issue #2686: perspectives in a context of their own whose promoted fields declare a ColumnName with upper-case
// letters. The schema stores each one folded to lower case, and the EF model has to map that same column, or the
// first query fails with "column does not exist". See MixedCaseColumnsTests.

/// <summary>A model kept in the document and in its mixed-case columns.</summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public record MixedCaseColumnsModel {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid Id { get; init; }

  /// <summary>An indexed number column declared in mixed case.</summary>
  [PhysicalField(ColumnName = "OrderTotal")]
  [Indexed]
  public int Total { get; init; }

  /// <summary>A text column declared in mixed case, with a length check.</summary>
  [PhysicalField(ColumnName = "CustomerName", MaxLength = 40)]
  public string? Customer { get; init; }
}

/// <summary>A Split model: its mixed-case columns are the only place its promoted values live.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public record MixedCaseSplitModel {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid Id { get; init; }

  /// <summary>An indexed text column declared in mixed case.</summary>
  [PhysicalField(ColumnName = "LaneCode")]
  [Indexed]
  public string? Lane { get; init; }

  /// <summary>A number column declared in mixed case.</summary>
  [PhysicalField(ColumnName = "RankValue")]
  public int Rank { get; init; }
}

/// <summary>Sets every promoted field of both models.</summary>
public record MixedCaseColumnsNoted : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid Id { get; init; }

  /// <summary>The total, and the rank.</summary>
  public required int Total { get; init; }

  /// <summary>The customer, and the lane.</summary>
  public required string Customer { get; init; }
}

/// <summary>Projects the document-and-columns model.</summary>
[WhizbangPerspective("mixed-case-columns")]
public class MixedCaseColumnsProjection : IPerspectiveFor<MixedCaseColumnsModel, MixedCaseColumnsNoted> {
  /// <inheritdoc />
  public MixedCaseColumnsModel Apply(MixedCaseColumnsModel currentData, MixedCaseColumnsNoted eventData) =>
    currentData with { Id = eventData.Id, Total = eventData.Total, Customer = eventData.Customer };
}

/// <summary>Projects the Split model.</summary>
[WhizbangPerspective("mixed-case-columns")]
public class MixedCaseSplitProjection : IPerspectiveFor<MixedCaseSplitModel, MixedCaseColumnsNoted> {
  /// <inheritdoc />
  public MixedCaseSplitModel Apply(MixedCaseSplitModel currentData, MixedCaseColumnsNoted eventData) =>
    currentData with { Id = eventData.Id, Lane = eventData.Customer, Rank = eventData.Total };
}

/// <summary>The context that holds the mixed-case models and nothing else.</summary>
[WhizbangDbContext("mixed-case-columns", Schema = "public")]
public partial class MixedCaseColumnsDbContext(DbContextOptions<MixedCaseColumnsDbContext> options) : DbContext(options) {
}
