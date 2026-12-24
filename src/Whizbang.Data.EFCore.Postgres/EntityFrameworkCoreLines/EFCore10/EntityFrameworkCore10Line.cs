// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

/// <summary>
/// The Entity Framework Core 10 line (#3167): EF Core 10 and the Npgsql provider 10, which net10.0 resolves. Compiled into
/// the net10.0 build alone (<see cref="IEntityFrameworkCoreLine"/>).
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore10/EntityFrameworkCore10LineTests.cs</tests>
internal sealed class EntityFrameworkCore10Line : IEntityFrameworkCoreLine {
  /// <inheritdoc />
  public Version ValidatedEfCoreMinimum { get; } = new(10, 0, 0);

  /// <inheritdoc />
  public Version ValidatedEfCoreExclusiveMaximum { get; } = new(11, 0, 0);

  /// <inheritdoc />
  public Version ValidatedNpgsqlMinimum { get; } = new(10, 0, 0);

  /// <inheritdoc />
  public Version ValidatedNpgsqlExclusiveMaximum { get; } = new(11, 0, 0);

  /// <inheritdoc />
  /// <remarks>upstream-workaround: dotnet/efcore#40026. False: EF Core 10.0.16 throws reading a JSON complex collection natively.</remarks>
  public bool ReadsJsonComplexCollectionsNatively => false;
}
