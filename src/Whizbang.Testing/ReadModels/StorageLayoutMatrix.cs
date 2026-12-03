// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Npgsql;

namespace Whizbang.Testing.ReadModels;

/// <summary>
/// Runs one test body under every storage layout a read model can be in (#2774), on one database, in the order a
/// deployment meets them: rows written before a storage option existed, the option turned on and part way through
/// converting them, every row converted, and the option turned off and every row converted back.
/// </summary>
/// <remarks>
/// <para>
/// The layouts are reached through the framework's own conversion functions, never by hand: the schema is created,
/// every storage option it declares is turned off so the seed is written as an earlier build writes it, the schema is
/// applied again (which turns each option on over the seeded rows), and the conversions are walked a batch at a time.
/// A model with no storage option has one layout, and the body runs against it under every name.
/// </para>
/// <para>
/// The body only reads: it runs four times over the same rows. Every layout runs, and a body that fails in any of them
/// fails the matrix with a <see cref="StorageLayoutMatrixException"/> naming each failing layout.
/// </para>
/// <para>
/// A mid-conversion layout needs at least two rows holding a value to convert, so that half of them can be.
/// </para>
/// </remarks>
/// <docs>operations/testing/read-model-sql#the-storage-layout-matrix</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/StorageLayoutMatrixTests.cs</tests>
[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
  Justification = "Only the quoted schema name is interpolated; table and column names are bound parameters.")]
[SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the quoted schema name is interpolated; table and column names are bound parameters.")]
public static class StorageLayoutMatrix {
  /// <summary>Every layout, in the order the matrix runs them.</summary>
  public static IReadOnlyList<StorageLayout> All { get; } =
    [StorageLayout.Unconverted, StorageLayout.MidConversion, StorageLayout.Converted, StorageLayout.ConvertedBack];

  /// <summary>Creates and seeds the schema, then runs <paramref name="bodyAsync"/> under every layout.</summary>
  /// <param name="dataSource">The test database.</param>
  /// <param name="createSchemaAsync">Creates the read models' schema, the generated way
  /// (<c>CreateWhizbangReadModelSchemaAsync</c>); called twice.</param>
  /// <param name="seedAsync">Writes the rows (<c>ReadModelSeeder</c>); called once.</param>
  /// <param name="bodyAsync">The test body, which reads the rows under the layout it is given.</param>
  /// <param name="schema">The schema the framework's tables live in.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="StorageLayoutMatrixException">The body failed under one or more layouts.</exception>
  public static Task RunAsync(
      NpgsqlDataSource dataSource,
      Func<CancellationToken, Task> createSchemaAsync,
      Func<CancellationToken, Task> seedAsync,
      Func<StorageLayout, CancellationToken, Task> bodyAsync,
      string schema = "public",
      CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
}
