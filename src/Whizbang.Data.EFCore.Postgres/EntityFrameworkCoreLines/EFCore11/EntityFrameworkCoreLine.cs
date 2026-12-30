// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

/// <summary>The Entity Framework Core line this build runs against (#3167).</summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore11/EntityFrameworkCore11LineTests.cs</tests>
internal static class EntityFrameworkCoreLine {
  /// <summary>The EF Core 11 line: this file is compiled into the net11.0 build alone.</summary>
  internal static IEntityFrameworkCoreLine Current { get; } = new EntityFrameworkCore11Line();
}
