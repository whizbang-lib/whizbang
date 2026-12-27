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
/// On the maintenance lane (#2910) the lease is the heavy slot's own connection, the one the work runs on: it is named
/// for the kind while the work holds the slot, then <c>RESET</c> gives it back its slot name
/// (<c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>) and it stays open, because the slot owns it. Off the lane the
/// lease opens a connection of its own and closes it on release; it lends that connection to work that asks for it
/// (<see cref="IHeavyWorkLease"/>, #3349).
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
  private readonly Func<NpgsqlConnection?>? _laneConnection;
  private readonly IOptions<HeavyWorkOptions> _options;
  private readonly ILogger _logger;
  private readonly TimeProvider _time;
  private readonly Random _random;

  internal PostgresHeavyWorkAdmission(
      Func<CancellationToken, ValueTask<NpgsqlConnection>> open,
      IOptions<HeavyWorkOptions> options,
      ILogger<PostgresHeavyWorkAdmission>? logger = null,
      TimeProvider? timeProvider = null,
      Random? random = null,
      Func<NpgsqlConnection?>? laneConnection = null) {
    ArgumentNullException.ThrowIfNull(open);
    ArgumentNullException.ThrowIfNull(options);
    _open = open;
    _laneConnection = laneConnection;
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
      sp.GetService<TimeProvider>(),
      laneConnection: PostgresArchiveConnection.AmbientLaneConnection));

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
  // backends the share allows. Returns the lease when the work is admitted; otherwise releases it here, which closes a
  // connection the admission opened and gives a lane slot's back its name.
  private async Task<(Lease? Lease, int Heavy, int Backends, int Limit)> _askAsync(
      string kind, HeavyWorkOptions options, CancellationToken cancellationToken) {
    var slot = _laneConnection?.Invoke();
    var connection = slot ?? await _open(cancellationToken).ConfigureAwait(false);
    var lease = new Lease(connection, ownsConnection: slot is null, kind, _logger);
    var admitted = false;
    try {
      var name = Prefix + kind;
      await using (var named = new WhizbangNpgsqlCommand("SELECT pg_catalog.set_config('application_name', @name, false)", connection)) {
        named.Parameters.AddWithValue("name", name.Length > MAX_APPLICATION_NAME ? name[..MAX_APPLICATION_NAME] : name);
        await named.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      }
      int heavy;
      int backends;
      int maxConnections;
      await using (var count = new WhizbangNpgsqlCommand("""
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
        admitted = true;
        return (lease, heavy, backends, limit);
      }
      return (null, heavy, backends, limit);
    } finally {
      if (!admitted) {
        await lease.DisposeAsync().ConfigureAwait(false);
      }
    }
  }

  // Resets the name (RESET returns it to the session's own: a pooled connection's, or a lane slot's), so a connection
  // never carries a heavy name it is not using. A connection the admission opened is closed all the same; a lane slot's
  // is left to its slot, and one the slot already closed has nothing to reset.
  private static async Task _releaseAsync(NpgsqlConnection connection, bool ownsConnection, string kind, ILogger logger) {
    try {
      if (ownsConnection || connection.State == System.Data.ConnectionState.Open) {
        await using var reset = new WhizbangNpgsqlCommand("RESET application_name", connection);
        await reset.ExecuteNonQueryAsync().ConfigureAwait(false);
      }
    } catch (Exception ex) {
      // A lost, broken or busy connection fails the reset (an NpgsqlException, or InvalidOperationException once it is
      // closed or while a command runs on it); the admission's own connection is closed below, and its name goes with
      // its backend; a slot's keeps the name until the slot recycles it.
      LogResetFailed(logger, kind, ex);
    } finally {
      if (ownsConnection) {
        await connection.DisposeAsync().ConfigureAwait(false);
      }
    }
  }

  /// <summary>An admitted piece of heavy work: its named connection, held until the work is done.</summary>
  private sealed class Lease(NpgsqlConnection connection, bool ownsConnection, string kind, ILogger logger) : IHeavyWorkLease {
    private int _released;

    public System.Data.Common.DbConnection? Connection => ownsConnection ? connection : null;

    public async ValueTask DisposeAsync() {
      if (Interlocked.Exchange(ref _released, 1) == 0) {
        await _releaseAsync(connection, ownsConnection, kind, logger).ConfigureAwait(false);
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
    Message = "Resetting the name of the connection that held heavy work {Kind} failed; a connection the admission opened is closed, a maintenance lane slot's keeps the name until the slot recycles it")]
  private static partial void LogResetFailed(ILogger logger, string kind, Exception exception);
}
