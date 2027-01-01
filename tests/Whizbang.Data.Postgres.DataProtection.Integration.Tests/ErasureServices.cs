// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Configuration;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Security;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// Two services that share one subject key database (#2980), each with its own database, perspective drain and erasure
/// follower. Nothing is hosted: a test drives each follower's poll itself, so every step is deterministic.
/// </summary>
internal sealed class ErasureServices : IAsyncDisposable {
  private ErasureServices(ErasureService first, ErasureService second) {
    First = first;
    Second = second;
  }

  public ErasureService First { get; }

  public ErasureService Second { get; }

  public IReadOnlyList<ErasureService> Both => [First, Second];

  public static async Task<ErasureServices> CreatePairAsync(CancellationToken ct) {
    var first = await ProtectedDrainDatabases.CreateAsync();
    var second = await ProtectedDrainDatabases.CreateSharingKeysAsync(first);
    return new ErasureServices(
      await ErasureService.StartAsync(first, ct, withWorkers: true, ownsDatabases: true),
      await ErasureService.StartAsync(second, ct, withWorkers: true, ownsDatabases: true));
  }

  /// <summary>Commits <paramref name="registration"/> in both services and waits until both projections applied it in each.</summary>
  public async Task RegisterInBothAsync(Guid member, MemberRegistered registration, CancellationToken ct) {
    foreach (var service in Both) {
      await service.CommitAndDrainAsync(member, registration, ct);
    }
  }

  /// <summary>Polls both services' followers; returns the first's progress.</summary>
  public async Task<SubjectErasureFollowerProgress> PollBothAsync(CancellationToken ct) {
    var first = await First.Follower.PollAsync(ct);
    await Second.Follower.PollAsync(ct);
    return first;
  }

  public async ValueTask DisposeAsync() {
    // The second service shares the first's key database, which the first drops: it goes first.
    await Second.DisposeAsync();
    await First.DisposeAsync();
  }
}

/// <summary>One instance of a service: its services, its drain when it runs one, its eraser and its follower.</summary>
internal sealed class ErasureService : IAsyncDisposable {
  private readonly ProtectedDrainWorkers? _workers;
  private readonly NpgsqlConnection _connection;
  private readonly bool _ownsDatabases;
  private bool _stopped;

  private ErasureService(ProtectedDrainDatabases databases, ServiceProvider services, ProtectedDrainWorkers? workers,
      NpgsqlConnection connection, bool ownsDatabases) {
    Databases = databases;
    Services = services;
    _workers = workers;
    _connection = connection;
    _ownsDatabases = ownsDatabases;
  }

  public ProtectedDrainDatabases Databases { get; }

  public ServiceProvider Services { get; }

  public ISubjectEraser Eraser => Services.GetRequiredService<ISubjectEraser>();

  public SubjectErasureFollower Follower => Services.GetRequiredService<SubjectErasureFollower>();

  /// <summary>
  /// A new instance of the service <paramref name="databases"/> holds, with nothing cached; with its drain running when
  /// <paramref name="withWorkers"/>, and its key store wrapped by <paramref name="wrapKeyStore"/> when given.
  /// </summary>
  public static async Task<ErasureService> StartAsync(ProtectedDrainDatabases databases, CancellationToken ct,
      Func<ISubjectKeyStore, ISubjectKeyStore>? wrapKeyStore = null, bool withWorkers = false, bool ownsDatabases = false,
      Action<IServiceCollection>? configure = null) {
    var services = await databases.ServicesAsync(wrapKeyStore, configure);
    var connection = new NpgsqlConnection(databases.ConnectionString);
    await connection.OpenAsync(ct);
    ProtectedDrainWorkers? workers = null;
    if (withWorkers) {
      await ProtectedDrainDatabases.RegisterAsync(connection, ProtectedDrainWorkers.Instance, ct);
      workers = ProtectedDrainWorkers.Create(services);
      await workers.StartAsync(ct);
    }
    return new ErasureService(databases, services, workers, connection, ownsDatabases);
  }

  /// <summary>Commits the registration and waits until both of its projections applied it.</summary>
  public Task CommitAndDrainAsync(Guid member, MemberRegistered registration, CancellationToken ct) =>
    CommitAndDrainAsync(member, registration, applications: 2, ct);

  /// <summary>Commits <paramref name="payload"/> on <paramref name="stream"/> and waits until it is applied that many times.</summary>
  public async Task CommitAndDrainAsync<TEvent>(Guid stream, TEvent payload, int applications, CancellationToken ct) where TEvent : notnull {
    var applied = _workers!.Applied.WaitAsync(streams => streams.Count(s => s == stream) >= applications, ct);
    await ProtectedDrainDatabases.CommitAsync(Services, _connection, ProtectedDrainWorkers.Instance, stream, payload, ct);
    await applied;
  }

  /// <summary>Commits the registration, sealed by <paramref name="sealedBy"/>: another instance, so this one has nothing cached.</summary>
  public Task CommitAsync(Guid member, MemberRegistered registration, IServiceProvider sealedBy, CancellationToken ct) =>
    ProtectedDrainDatabases.CommitAsync(sealedBy, _connection, ProtectedDrainWorkers.Instance, member, registration, ct);

  /// <summary>Text the service database holds anywhere in <typeparamref name="TModel"/>'s table.</summary>
  public async Task<string> TextOfAsync<TModel>(CancellationToken ct) where TModel : class =>
    await Databases.TextOfAsync(await Databases.TableAsync<TModel>(), ct);

  /// <summary>One value the service database answers.</summary>
  public async Task<T> ScalarAsync<T>(string sql, CancellationToken ct) {
    await using var command = new NpgsqlCommand(sql, _connection);
    return (T)(await command.ExecuteScalarAsync(ct))!;
  }

  /// <summary>Runs a statement on the service database.</summary>
  public async Task ExecuteAsync(string sql, CancellationToken ct) {
    await using var command = new NpgsqlCommand(sql, _connection);
    await command.ExecuteNonQueryAsync(ct);
  }

  /// <summary>The directory entry's phone, read through a lens as an application reads it.</summary>
  public async Task<string?> ReadPhoneAsync(Guid member, CancellationToken ct) {
    await using var scope = Services.CreateAsyncScope();
    var read = await new EFCorePostgresLensQuery<DirectoryEntryModel>(
      scope.ServiceProvider.GetRequiredService<ProtectedDrainDbContext>(), await Databases.TableAsync<DirectoryEntryModel>(),
      Services.GetRequiredService<IScopeContextAccessor>(),
      Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global }))
      .GetByIdAsync(member, ct);
    return read?.Phone;
  }

  /// <summary>Stops the instance's drain, as a service that goes down.</summary>
  public async Task StopAsync() {
    if (!_stopped && _workers is not null) {
      _stopped = true;
      await _workers.DisposeAsync();
    }
  }

  public async ValueTask DisposeAsync() {
    await StopAsync();
    await _connection.DisposeAsync();
    if (_ownsDatabases) {
      await Databases.DisposeAsync();
    }
  }
}
