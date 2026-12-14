// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// Creates <see cref="DapperPostgresPerspectiveStore{TModel}"/> instances from the table registered for
/// each model type in <see cref="PerspectiveDocumentModels"/> (#3021).
/// </summary>
/// <param name="connectionString">The PostgreSQL connection string.</param>
/// <param name="jsonOptions">The serializer options for document serialization.</param>
/// <docs>fundamentals/perspectives/registry</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTurnkeyPerspectiveTests.cs</tests>
internal sealed class DapperPerspectiveStoreFactory(
    string connectionString,
    JsonSerializerOptions jsonOptions) : IPerspectiveStoreFactory {
  /// <inheritdoc />
  public IPerspectiveStore<TModel> Create<TModel>(IServiceProvider serviceProvider) where TModel : class {
    if (!PerspectiveDocumentModels.TryGetTable(typeof(TModel), out var tableName)) {
      throw new InvalidOperationException(
        $"No perspective table is registered for model '{TypeNameFormatter.DisplayName(typeof(TModel))}'. " +
        "Ensure the perspective schema module initializer ran or register IPerspectiveStore<TModel> explicitly.");
    }
    return new DapperPostgresPerspectiveStore<TModel>(connectionString, tableName, jsonOptions);
  }
}
