// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using HotChocolate;
using HotChocolate.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Core.Interfaces;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.Postgres.DataProtection.Integration.Tests.Generated;
using Whizbang.Testing.Containers;
using Whizbang.Transports.HotChocolate;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// One service for the GraphQL lens tests: the turnkey Entity Framework Core registration over its own database, a
/// subject key database, the GraphQL server with the generated lens fields, and the profiles the tests read, written by
/// the perspective worker from published events. Nothing writes after the seed.
/// </summary>
public sealed class GraphQLLensHost : IAsyncInitializer, IAsyncDisposable {
  /// <summary>The tenant every query runs as.</summary>
  public const string TENANT = "tenant-a";

  /// <summary>The first profile.</summary>
  public static readonly ProfileOpened Ada = new() {
    ProfileId = Guid.CreateVersion7(),
    Name = "one",
    Nickname = "ada",
    Secret = "secret-1",
    Email = "ada@example.com",
    Score = 11,
  };

  /// <summary>The second profile.</summary>
  public static readonly ProfileOpened Bob = new() {
    ProfileId = Guid.CreateVersion7(),
    Name = "two",
    Nickname = "bob",
    Secret = "secret-2",
    Email = "bob@example.com",
    Score = 22,
  };

  private PerTestDatabase _service;
  private PerTestDatabase _keys;
  private IHost? _host;

  /// <summary>The GraphQL executor of the started service.</summary>
  public IRequestExecutor Executor { get; private set; } = null!;

  /// <summary>The started service's provider.</summary>
  public IServiceProvider Services => _host!.Services;

  /// <summary>The service database's connection string.</summary>
  public string ConnectionString => _service.ConnectionString;

  /// <inheritdoc/>
  public async Task InitializeAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _service = await PerTestDatabaseFactory.CreateAsync("gql_prot");
    _keys = await PerTestDatabaseFactory.CreateAsync("gql_keys");

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = _service.ConnectionString });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    _ = builder.Services.AddWhizbang().WithEFCore<ProtectedDrainDbContext>().WithDriver.Postgres;
    builder.Services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keys.ConnectionString;
      options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    builder.Services.AddScoped<IProfileLens, ProfileLens>();
    builder.Services.AddScoped<IProfileListLens, ProfileListLens>();
    builder.Services.AddScoped<IWholeProfileLens, WholeProfileLens>();
    builder.Services.AddGraphQL().WithoutRequestTimeLimit()
      // The generated lens fields extend the application's query type, so a host declares one.
      .AddQueryType<Query>()
      .AddWhizbangLenses()
      .AddWhizbangLensQueries()
      .ModifyRequestOptions(o => o.IncludeExceptionDetails = true);

    _host = builder.Build();
    await _host.StartAsync();
    await _host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(CancellationToken.None);
    await _seedAsync(_host.Services);
    Executor = await _host.Services.GetRequestExecutorAsync();
  }

  /// <summary>Runs <paramref name="query"/> as a caller in <see cref="TENANT"/>, the way the scope middleware sets it.</summary>
  public async Task<string> ExecuteAsync(string query) {
    var accessor = _host!.Services.GetRequiredService<IScopeContextAccessor>();
    var previous = accessor.Current;
    accessor.Current = _callerIn(TENANT, shouldPropagate: false);
    try {
      return (await Executor.ExecuteAsync(query)).ToJson();
    } finally {
      accessor.Current = previous;
    }
  }

  /// <summary>The stored document of <paramref name="profile"/>, as the database holds it.</summary>
  public async Task<string> StoredDocumentAsync(Guid profile) {
    string table;
    await using (var scope = _host!.Services.CreateAsyncScope()) {
      table = scope.ServiceProvider.GetRequiredService<ProtectedDrainDbContext>().Model
        .FindEntityType(typeof(PerspectiveRow<ProfileModel>))!.GetTableName()!;
    }
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"SELECT data::text FROM \"{table}\" WHERE id = @id", connection);
    command.Parameters.AddWithValue("id", profile);
    return (string)(await command.ExecuteScalarAsync())!;
  }

  /// <inheritdoc/>
  public async ValueTask DisposeAsync() {
    if (_host is not null) {
      await _host.StopAsync(CancellationToken.None);
      _host.Dispose();
    }
    NpgsqlConnection.ClearAllPools();
    if (_service.Name is not null) {
      await PerTestDatabaseFactory.DropAsync(_service.Name);
    }
    if (_keys.Name is not null) {
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }

  private static ImmutableScopeContext _callerIn(string tenant, bool shouldPropagate) =>
    new(new SecurityExtraction {
      Scope = new PerspectiveScope { TenantId = tenant },
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = new Dictionary<string, string>(),
      Source = "GraphQLLensHost",
    }, shouldPropagate);

  // Each profile is written the way a service writes one: an event published as a caller in its tenant, applied by the
  // perspective worker, the only writer of a sealed member. The seed waits on the perspective's applied signal.
  private static async Task _seedAsync(IServiceProvider services) {
    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var subscription = services.GetRequiredService<IPerspectiveSyncSignaler>()
      .Subscribe(typeof(ProfilePerspective), _ => applied.TrySetResult());
    var accessor = services.GetRequiredService<IScopeContextAccessor>();
    var previous = accessor.Current;
    accessor.Current = _callerIn(TENANT, shouldPropagate: true);
    try {
      var dispatcher = services.GetRequiredService<IDispatcher>();
      await dispatcher.PublishAsync(Ada);
      await dispatcher.PublishAsync(Bob);
    } finally {
      accessor.Current = previous;
    }
    while (true) {
      var signal = applied.Task;
      if (await _storedAsync(services, Ada.ProfileId) && await _storedAsync(services, Bob.ProfileId)) {
        return;
      }
      await signal.WaitAsync(TimeSpan.FromSeconds(60));
      applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
  }

  private static async Task<bool> _storedAsync(IServiceProvider services, Guid profile) {
    await using var scope = services.CreateAsyncScope();
    return await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<ProfileModel>>().GetByStreamIdAsync(profile) is not null;
  }
}
