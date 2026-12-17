// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.Postgres.Querying;

/// <summary>
/// Runs a statement of Whizbang's SQL engine on a PostgreSQL connection and reads the rows back the way the perspective
/// stores do (#3166): the documents through the persistence serializer, a protected document's keys prefetched first so
/// its sealed members open, a model's promoted-only members hydrated from their columns.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public static class PostgresPerspectiveQueryReader {
  // The first promoted column of a split model: after the row's id, created, updated, version, data, scope and metadata
  // (the dialect's ReadRows), and the column reader counts from it.
  private const int SPLIT_COLUMNS_ORDINAL = 7;

  /// <summary>
  /// Reads the rows <paramref name="request"/> asks for (and, when asked, counts every row its filter matches) on
  /// <paramref name="connection"/>, which the caller owns and has opened.
  /// </summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="connection">An open connection.</param>
  /// <param name="dialect">The dialect that writes the statements.</param>
  /// <param name="request">The request, its life-key flag left for this method to probe.</param>
  /// <param name="documents">The options the documents were written with.</param>
  /// <param name="includeTotalCount">Whether to count every matching row as well.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The rows, and the count when asked.</returns>
  public static async Task<PerspectiveQueryResult<TModel>> ReadAsync<TModel>(
      NpgsqlConnection connection, IPerspectiveSqlDialect dialect, PerspectiveSqlRequest request, JsonSerializerOptions documents,
      bool includeTotalCount, CancellationToken cancellationToken) where TModel : class {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(dialect);
    ArgumentNullException.ThrowIfNull(request);
    ArgumentNullException.ThrowIfNull(documents);

    var shape = await PerspectiveLifeKeys.ShapeAsync(connection, null, request.Table, cancellationToken);
    SplitPhysicalFieldRegistry.TryGet<TModel>(out var split);
    var probed = request with {
      TableHasLives = shape != PerspectiveLifeKeyShape.NoLives,
      SplitColumns = split?.Columns ?? [],
      Database = connection.Database,
    };

    var rows = new List<PerspectiveRow<TModel>>();
    await using (var command = _command(connection, dialect.ReadRows(probed))) {
      await using var reader = await command.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        rows.Add(await _rowAsync(reader, split, documents, cancellationToken));
      }
    }

    int? total = null;
    if (includeTotalCount) {
      await using var count = _command(connection, dialect.CountRows(probed));
      total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }
    return new PerspectiveQueryResult<TModel>(rows, total);
  }

  private static WhizbangNpgsqlCommand _command(NpgsqlConnection connection, PerspectiveSqlStatement statement) {
    var command = new WhizbangNpgsqlCommand(statement.Sql, connection);
    foreach (var (name, value) in statement.Parameters) {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    return command;
  }

  // Columns in the order the dialect selects them: id, created_at, updated_at, version, data, scope, metadata, then the
  // promoted-only columns.
  private static async Task<PerspectiveRow<TModel>> _rowAsync<TModel>(
      NpgsqlDataReader reader, SplitPhysicalFieldMap<TModel>? split, JsonSerializerOptions documents,
      CancellationToken cancellationToken) where TModel : class {
    TModel? data = null;
    if (!await reader.IsDBNullAsync(4, cancellationToken)) {
      var json = reader.GetString(4);
      // #2918: the keys a protected model's sealed members name are cached before the synchronous converter reads them.
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), json, cancellationToken);
      data = (TModel?)JsonSerializer.Deserialize(json, documents.GetTypeInfo(typeof(TModel)));
      if (data is not null && split is not null) {
        data = split.Hydrate(data, new NpgsqlPhysicalColumnReader(reader, split.Columns, documents, firstOrdinal: SPLIT_COLUMNS_ORDINAL));
      }
    }

    return new PerspectiveRow<TModel> {
      Id = reader.GetGuid(0),
      CreatedAt = reader.GetDateTime(1),
      UpdatedAt = reader.GetDateTime(2),
      Version = reader.GetInt32(3),
      Data = data!,
      Scope = await _documentAsync<PerspectiveScope>(reader, 5, documents, cancellationToken) ?? new PerspectiveScope(),
      Metadata = await _documentAsync<PerspectiveMetadata>(reader, 6, documents, cancellationToken) ?? new PerspectiveMetadata(),
    };
  }

  private static async Task<T?> _documentAsync<T>(NpgsqlDataReader reader, int ordinal, JsonSerializerOptions documents, CancellationToken cancellationToken)
      where T : class =>
    await reader.IsDBNullAsync(ordinal, cancellationToken)
      ? null
      : (T?)JsonSerializer.Deserialize(reader.GetString(ordinal), documents.GetTypeInfo(typeof(T)));
}
