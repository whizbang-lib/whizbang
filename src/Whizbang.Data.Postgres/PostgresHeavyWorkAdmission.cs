// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>RED stub (#2913): admits everything at once, holding nothing.</summary>
internal sealed class PostgresHeavyWorkAdmission : IHeavyWorkAdmission {
  internal const string APPLICATION_NAME_PREFIX = "whizbang-heavy-";

  internal PostgresHeavyWorkAdmission(
      Func<CancellationToken, ValueTask<NpgsqlConnection>> open,
      IOptions<HeavyWorkOptions> options,
      ILogger<PostgresHeavyWorkAdmission>? logger = null,
      TimeProvider? timeProvider = null,
      Random? random = null) {
    _ = (open, options, logger, timeProvider, random);
  }

  internal string Prefix { get; init; } = APPLICATION_NAME_PREFIX;

  public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) =>
    Task.FromResult<IAsyncDisposable?>(new Nothing());

  private sealed class Nothing : IAsyncDisposable {
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
