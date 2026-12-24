// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

/// <summary>
/// The Entity Framework Core 11 line (#3167): EF Core 11 and the Npgsql provider 11, which net11.0 resolves. Compiled into
/// the net11.0 build alone (<see cref="IEntityFrameworkCoreLine"/>).
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore11/EntityFrameworkCore11LineTests.cs</tests>
internal sealed class EntityFrameworkCore11Line : IEntityFrameworkCoreLine {
  /// <inheritdoc />
  public Version ValidatedEfCoreMinimum { get; } = new(11, 0, 0);

  /// <inheritdoc />
  public Version ValidatedEfCoreExclusiveMaximum { get; } = new(12, 0, 0);

  /// <inheritdoc />
  public Version ValidatedNpgsqlMinimum { get; } = new(11, 0, 0);

  /// <inheritdoc />
  public Version ValidatedNpgsqlExclusiveMaximum { get; } = new(12, 0, 0);

  /// <inheritdoc />
  /// <remarks>upstream-workaround: dotnet/efcore#40026. False: EF Core 11.0.1 throws reading a JSON complex collection natively.</remarks>
  public bool ReadsJsonComplexCollectionsNatively => false;
}
