// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// Issue #2686 on the Dapper driver: a Split perspective whose promoted fields declare a <c>ColumnName</c> with
/// upper-case letters. The columns are the only copy of the values, so every write and every reload reaches them.
/// </summary>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperMixedCaseColumnsTests.cs</tests>
public class DapperMixedCasePerspective : IPerspectiveFor<DapperMixedCaseModel, DapperMixedCaseNoted> {
  /// <inheritdoc />
  public DapperMixedCaseModel Apply(DapperMixedCaseModel currentData, DapperMixedCaseNoted @event) =>
    currentData with { Id = @event.StreamId, Lane = @event.Lane, Rank = @event.Rank };
}

/// <summary>A Split model whose promoted columns are declared in mixed case.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public record DapperMixedCaseModel {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid Id { get; init; }

  /// <summary>An indexed text column with a length check.</summary>
  [PhysicalField(ColumnName = "LaneCode", MaxLength = 40)]
  [Indexed]
  public string? Lane { get; init; }

  /// <summary>A number column.</summary>
  [PhysicalField(ColumnName = "RankValue")]
  public int Rank { get; init; }
}

/// <summary>Sets both promoted fields.</summary>
public record DapperMixedCaseNoted : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The lane.</summary>
  public required string Lane { get; init; }

  /// <summary>The rank.</summary>
  public required int Rank { get; init; }
}

[JsonSerializable(typeof(DapperMixedCaseModel))]
[JsonSerializable(typeof(PerspectiveScope))]
internal sealed partial class DapperMixedCaseJsonContext : JsonSerializerContext;
