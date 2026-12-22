// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

/// <summary>
/// What the tests see differently on the EF Core 11 line (#3167): EF Core 11 and the Npgsql provider 11, which net11.0 resolves. Compiled into the net11.0 build of this suite
/// alone, as the library's own line folders are, so a test names the difference once instead of a compiler symbol.
/// </summary>
internal static class EntityFrameworkCoreLineExpectations {
  /// <summary>The row id as the SQL names it where a strongly typed id is matched with it (a stream id, #2518). EF Core 11 drops the redundant cast of the uuid row id: <c>w.id</c>, the same column and the same index.</summary>
  /// <param name="alias">The table alias, <c>w</c> or <c>w0</c>.</param>
  /// <returns>The id column as written into the SQL.</returns>
  public static string StrongIdKey(string alias) => $"{alias}.id";

  /// <summary>The function an ExecuteUpdate setter writes a nullable value into a document with. The provider 11 sets a nullable value inside a document with <c>jsonb_set_lax</c>, which writes a null as JSON null.</summary>
  public const string JSON_SET_FUNCTION = "jsonb_set_lax";

  /// <summary>
  /// What a second model element mapped to the data column (which the complex property owns) throws when a query runs.
  /// EF Core 11 builds the model and fails compiling the query's JSON reader (<see cref="InvalidOperationException"/>, no coercion from string to a stream).
  /// </summary>
  public static Type SharedDataColumnException => typeof(InvalidOperationException);

  /// <summary>What binding a DateTimeOffset with a non-UTC offset as a parameter throws. Npgsql 11 wraps that refusal in an <see cref="InvalidCastException"/> naming the parameter.</summary>
  public static Type NonUtcOffsetParameterException => typeof(InvalidCastException);

  /// <summary>
  /// The WHERE clause of <c>EF.Functions.JsonContains(r.Data, "{\"Title\":\"abc\"}")</c> over the complex data
  /// property, or null when it does not translate. The provider 11 translates it over the complex property, with the bare column on the left (a GIN index can answer it).
  /// </summary>
  public static string? NpgsqlJsonContainsOverTheComplexProperty => "WHERE w.data @> '{\"Title\":\"abc\"}'";

  /// <summary>The WHERE clause of <c>EF.Functions.JsonExists(r.Data, "Title")</c>, or null when it does not translate.</summary>
  public static string? NpgsqlJsonExistsOverTheComplexProperty => "WHERE w.data ? 'Title'";
}
