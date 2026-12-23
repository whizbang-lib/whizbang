// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

/// <summary>The Entity Framework Core line this build runs against (#3167).</summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore10/EntityFrameworkCore10LineTests.cs</tests>
internal static class EntityFrameworkCoreLine {
  /// <summary>The EF Core 10 line: this file is compiled into the net10.0 build alone.</summary>
  internal static IEntityFrameworkCoreLine Current { get; } = new EntityFrameworkCore10Line();
}
