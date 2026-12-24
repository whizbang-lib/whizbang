// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.EntityFrameworkCoreLines;

/// <summary>
/// What differs between the Entity Framework Core lines the library supports (#3167): net10.0 resolves EF Core 10 and
/// the Npgsql provider 10, net11.0 EF Core 11 and the Npgsql provider 11 (Directory.Packages.props).
/// </summary>
/// <remarks>
/// <para>
/// Each line has one implementation, in <c>EFCore10/</c> or <c>EFCore11/</c> beside this file. A build compiles only
/// the folder of the line its target framework resolves (<c>WhizbangEntityFrameworkCoreLine</c>, Directory.Build.targets),
/// so each implementation is written against its own packages and the library holds no compiler symbols for EF Core.
/// Each folder also declares <see cref="EntityFrameworkCoreLine.Current"/>, the line the code runs against.
/// </para>
/// <para>
/// A behavior difference between the lines becomes a member here. A difference in an Entity Framework Core member the
/// library overrides is the overriding member itself, as a partial of its class in each line's folder (the query
/// compiler's <c>ExtractParameters</c>, whose parameters EF Core 11 changed). The library names no compiler symbol for
/// EF Core: if a difference ever needs one, it goes in one shim file, never at a call site.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore10/EntityFrameworkCore10LineTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EntityFrameworkCoreLines/EFCore11/EntityFrameworkCore11LineTests.cs</tests>
internal interface IEntityFrameworkCoreLine {
  /// <summary>The lowest Entity Framework Core version the jsonb containment rewrite was verified against on this line.</summary>
  Version ValidatedEfCoreMinimum { get; }

  /// <summary>The first Entity Framework Core version the rewrite has NOT been verified against on this line.</summary>
  Version ValidatedEfCoreExclusiveMaximum { get; }

  /// <summary>The lowest Npgsql provider version the rewrite was verified against on this line.</summary>
  Version ValidatedNpgsqlMinimum { get; }

  /// <summary>The first Npgsql provider version the rewrite has NOT been verified against on this line.</summary>
  Version ValidatedNpgsqlExclusiveMaximum { get; }

  /// <summary>
  /// Whether a native AOT executable on this line can read an entity holding a JSON complex collection.
  /// </summary>
  /// <remarks>
  /// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). Where it cannot, the
  /// generated configuration maps a perspective row's scope as one converted value
  /// (<see cref="Perspectives.PerspectiveScopeMapping"/>, #3297), because the scope's extensions are a complex
  /// collection. Measured: the read throws "Model building is not supported" on EF Core 10.0.16 and 11.0.1, and on the
  /// EF Core 12 daily build of 2026-12-22. When a line's release carries the fix, set this to true on that line alone and
  /// its rows go back to the complex mapping.
  /// </remarks>
  bool ReadsJsonComplexCollectionsNatively { get; }
}
