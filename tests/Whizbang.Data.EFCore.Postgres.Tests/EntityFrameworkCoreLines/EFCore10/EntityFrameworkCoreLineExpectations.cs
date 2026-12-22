// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

/// <summary>
/// What the tests see differently on the EF Core 10 line (#3167): EF Core 10 and the Npgsql provider 10, which net10.0 resolves. Compiled into the net10.0 build of this suite
/// alone, as the library's own line folders are, so a test names the difference once instead of a compiler symbol.
/// </summary>
internal static class EntityFrameworkCoreLineExpectations {
  /// <summary>The row id as the SQL names it where a strongly typed id is matched with it (a stream id, #2518). EF Core 10 casts the row id to uuid where a predicate, an ordering or a jsonb value names it: <c>w.id::uuid</c>.</summary>
  /// <param name="alias">The table alias, <c>w</c> or <c>w0</c>.</param>
  /// <returns>The id column as written into the SQL.</returns>
  public static string StrongIdKey(string alias) => $"{alias}.id::uuid";

  /// <summary>The function an ExecuteUpdate setter writes a nullable value into a document with. The provider 10 sets a value inside a document with <c>jsonb_set</c>.</summary>
  public const string JSON_SET_FUNCTION = "jsonb_set";

  /// <summary>
  /// What a second model element mapped to the data column (which the complex property owns) throws when a query runs.
  /// EF Core 10 refuses the model: the column is already the complex property's (<see cref="ArgumentException"/>, an item with the same key).
  /// </summary>
  public static Type SharedDataColumnException => typeof(ArgumentException);

  /// <summary>What binding a DateTimeOffset with a non-UTC offset as a parameter throws. Npgsql 10 refuses to bind it with an <see cref="ArgumentException"/>.</summary>
  public static Type NonUtcOffsetParameterException => typeof(ArgumentException);

  /// <summary>
  /// The WHERE clause of <c>EF.Functions.JsonContains(r.Data, "{\"Title\":\"abc\"}")</c> over the complex data
  /// property, or null when it does not translate. The provider 10 does not translate it over a complex property: null.
  /// </summary>
  public static string? NpgsqlJsonContainsOverTheComplexProperty => null;

  /// <summary>The WHERE clause of <c>EF.Functions.JsonExists(r.Data, "Title")</c>, or null when it does not translate.</summary>
  public static string? NpgsqlJsonExistsOverTheComplexProperty => null;
}
