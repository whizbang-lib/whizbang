// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The server-wide admission of heavy work on PostgreSQL (#2913): a lease is a connection named
/// <c>whizbang-heavy-&lt;kind&gt;</c>, admitted only while fewer than <see cref="HeavyWorkOptions.MaxConcurrent"/> other
/// such connections exist anywhere on the server and the server's backends are below
/// <see cref="HeavyWorkOptions.MaxBackendShare"/> of its <c>max_connections</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>pg_stat_activity</c> spans every database on the server, and a backend's <c>application_name</c> is visible to
/// every role, so the services sharing a server count each other's heavy work without a table, a lock or a channel in
/// common: advisory locks and tables are per database. A connection names itself first and counts the others second,
/// so two that ask at the same moment each see the other, and the cap is never passed; at worst both defer, and their
/// jittered retries part them.
/// </para>
/// <para>
/// The lease holds its connection, named, until it is disposed, so the slot is counted while the work runs, whichever
/// connections the work itself uses. The name is reset before the connection goes back to the pool. Refused work waits
/// a delay drawn from half to one and a half times <see cref="HeavyWorkOptions.RetryDelay"/> and asks again, until
/// <see cref="HeavyWorkOptions.MaxWait"/> would pass; then it is deferred.
/// </para>
/// <para>
/// Where a host has a connection lane reserved for maintenance, the lease's connection is the one to take from it: the
/// connection that holds the slot is then the one the work runs on.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeavyWorkAdmissionTests.cs</tests>
internal sealed partial class PostgresHeavyWorkAdmission : IHeavyWorkAdmission {
  /// <summary>The prefix every heavy connection's <c>application_name</c> starts with, on every service.</summary>
  internal const string APPLICATION_NAME_PREFIX = "whizbang-heavy-";

  // A backend's application_name keeps at most NAMEDATALEN - 1 bytes; the kind is cut to fit.
  private const int MAX_APPLICATION_NAME = 63;

  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open;
  private readonly IOptions<HeavyWorkOptions> _options;
  private readonly ILogger _logger;
  private readonly TimeProvider _time;
  private readonly Random _random;

  internal PostgresHeavyWorkAdmission(
      Func<CancellationToken, ValueTask<NpgsqlConnection>> open,
      IOptions<HeavyWorkOptions> options,
      ILogger<PostgresHeavyWorkAdmission>? logger = null,
      TimeProvider? timeProvider = null,
      Random? random = null) {
    ArgumentNullException.ThrowIfNull(open);
    ArgumentNullException.ThrowIfNull(options);
    _open = open;
    _options = options;
    _logger = (ILogger?)logger ?? NullLogger.Instance;
    _time = timeProvider ?? TimeProvider.System;
    _random = random ?? Random.Shared;
  }

  /// <summary>
  /// The prefix the admission names its connections with and counts. Always <see cref="APPLICATION_NAME_PREFIX"/> in a
  /// host; a test gives each case a prefix of its own, so cases sharing a server do not count each other.
  /// </summary>
  internal string Prefix { get; init; } = APPLICATION_NAME_PREFIX;

  /// <summary>
  /// Registers the admission over the driver's <see cref="PostgresArchiveConnection"/>, with its options bound from
  /// <c>Whizbang:HeavyWork</c>; both drivers call it, so the admission is turn-key on either.
  /// </summary>
  /// <param name="services">The driver's service collection.</param>
  internal static void Register(IServiceCollection services) =>
    services.AddWhizbangHeavyWorkAdmission(sp => new PostgresHeavyWorkAdmission(
      sp.GetRequiredService<PostgresArchiveConnection>().Open,
      sp.GetRequiredService<IOptions<HeavyWorkOptions>>(),
      sp.GetService<ILogger<PostgresHeavyWorkAdmission>>(),
      sp.GetService<TimeProvider>()));

  /// <inheritdoc />
  public async Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(kind);
    var options = _options.Value;
    if (!options.Enabled) {
      return Unadmitted.Instance;
    }
    var deadline = _time.GetUtcNow() + options.MaxWait;
    while (true) {
      var (lease, heavy, backends, limit) = await _askAsync(kind, options, cancellationToken).ConfigureAwait(false);
      if (lease is not null) {
        return lease;
      }
      var wait = options.RetryDelay * (0.5 + _random.NextDouble());
      if (_time.GetUtcNow() + wait > deadline) {
        LogDeferred(_logger, kind, heavy, options.MaxConcurrent, backends, limit);
        return null;
      }
      await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
    }
  }

  // Names a connection for the kind, then counts: the other heavy connections on the server, every backend, and the
  // backends the share allows. Returns the lease when the work is admitted; otherwise closes the connection.
  private async Task<(Lease? Lease, int Heavy, int Backends, int Limit)> _askAsync(
      string kind, HeavyWorkOptions options, CancellationToken cancellationToken) {
    // Owned until a lease takes it; whatever else happens (refused, or a statement failed), it is closed here.
    NpgsqlConnection? owned = await _open(cancellationToken).ConfigureAwait(false);
    var connection = owned;
    try {
      var name = Prefix + kind;
      await using (var named = new NpgsqlCommand("SELECT pg_catalog.set_config('application_name', @name, false)", connection)) {
        named.Parameters.AddWithValue("name", name.Length > MAX_APPLICATION_NAME ? name[..MAX_APPLICATION_NAME] : name);
        await named.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
      int heavy;
      int backends;
      int maxConnections;
      await using (var count = new NpgsqlCommand("""
          SELECT count(*) FILTER (WHERE a.application_name LIKE @prefix AND a.pid <> pg_catalog.pg_backend_pid())::INTEGER,
                 count(*)::INTEGER,
                 pg_catalog.current_setting('max_connections')::INTEGER
          FROM pg_catalog.pg_stat_activity a
          """, connection)) {
        count.Parameters.AddWithValue("prefix", Prefix + "%");
        await using var reader = await count.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        (heavy, backends, maxConnections) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
      }
      var limit = (int)Math.Floor(maxConnections * options.MaxBackendShare);
      if (heavy < options.MaxConcurrent && backends < limit) {
        LogAdmitted(_logger, kind, heavy, options.MaxConcurrent);
        owned = null;
        return (new Lease(connection, kind, _logger), heavy, backends, limit);
      }
      return (null, heavy, backends, limit);
    } finally {
      if (owned is not null) {
        await _closeAsync(owned, kind, _logger).ConfigureAwait(false);
      }
    }
  }

  // Resets the name before the connection goes back to the pool, so a pooled connection never carries a heavy name it
  // is not using; a connection the reset fails on is closed all the same, and the failure is logged.
  private static async Task _closeAsync(NpgsqlConnection connection, string kind, ILogger logger) {
    try {
      await using var reset = new NpgsqlCommand("RESET application_name", connection);
      await reset.ExecuteNonQueryAsync().ConfigureAwait(false);
    } catch (Exception ex) {
      // A lost or broken connection fails the reset (an NpgsqlException, or InvalidOperationException once it is
      // closed); either way the connection is closed below, and the name goes with its backend.
      LogResetFailed(logger, kind, ex);
    } finally {
      await connection.DisposeAsync().ConfigureAwait(false);
    }
  }

  /// <summary>An admitted piece of heavy work: its named connection, held until the work is done.</summary>
  private sealed class Lease(NpgsqlConnection connection, string kind, ILogger logger) : IAsyncDisposable {
    private int _released;

    public async ValueTask DisposeAsync() {
      if (Interlocked.Exchange(ref _released, 1) == 0) {
        await _closeAsync(connection, kind, logger).ConfigureAwait(false);
      }
    }
  }

  /// <summary>Work admitted with nothing held, because admission is switched off.</summary>
  private sealed class Unadmitted : IAsyncDisposable {
    internal static readonly Unadmitted Instance = new();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Heavy work {Kind} admitted: {Heavy} other heavy connection(s) on the server, of {MaxConcurrent} allowed")]
  private static partial void LogAdmitted(ILogger logger, string kind, int heavy, int maxConcurrent);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Heavy work {Kind} deferred: the database server is busy ({Heavy} heavy connection(s) of {MaxConcurrent} allowed, " +
              "{Backends} backend(s) of {Limit} allowed); it runs on a later cycle")]
  private static partial void LogDeferred(ILogger logger, string kind, int heavy, int maxConcurrent, int backends, int limit);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Resetting the name of the connection that held heavy work {Kind} failed; the connection is closed")]
  private static partial void LogResetFailed(ILogger logger, string kind, Exception exception);
}
