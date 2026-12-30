// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using HotChocolate.Execution;
using HotChocolate.Types;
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
using Whizbang.Core.Querying;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;
using Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline.Generated;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// One service, started once for the whole baseline: the turnkey Entity Framework Core registration over its own
/// database, a subject key store for the protected model, the GraphQL server with the generated lens fields, and the
/// seed rows of every baseline model. Nothing writes after the seed, so every test reads the same rows.
/// </summary>
public abstract class BaselineHost(QueryEngine engine) : IAsyncInitializer, IAsyncDisposable {
  /// <summary>The tenant every query runs as.</summary>
  public const string TENANT = "tenant-a";

  /// <summary>The other tenant; its rows must never be returned.</summary>
  public const string OTHER_TENANT = "tenant-b";

  private PerTestDatabase _service;
  private PerTestDatabase _keys;
  private IHost? _host;

  /// <summary>The engine this service runs its generated lens fields on.</summary>
  public QueryEngine Engine { get; } = engine;

  /// <summary>The GraphQL executor of the started service.</summary>
  public IRequestExecutor Executor { get; private set; } = null!;

  /// <summary>The started service's provider.</summary>
  public IServiceProvider Services => _host!.Services;

  /// <summary>The service database's connection string.</summary>
  public string ConnectionString => _service.ConnectionString;

  /// <inheritdoc/>
  public async Task InitializeAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _service = await PerTestDatabaseFactory.CreateAsync("gql_base");
    _keys = await PerTestDatabaseFactory.CreateAsync("gql_keys");

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = _service.ConnectionString,
      // The engine the generated lens fields run on, set the way a service sets it (#3166).
      ["Whizbang:Core:QueryEngine"] = Engine.ToString(),
    });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    _ = builder.Services.AddWhizbang().WithEFCore<BaselineDbContext>().WithDriver.Postgres;
    builder.Services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keys.ConnectionString;
      options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    _addLenses(builder.Services);
    _replaceOrderLensQuery(builder.Services);
    // No query type of the host's own: the generated registration adds the one its fields extend (#3178).
    builder.Services.AddGraphQL().WithoutRequestTimeLimit()
      .AddWhizbangLenses()
      .AddWhizbangLensQueries()
      // The reason each error case fails today is part of the baseline.
      .ModifyRequestOptions(o => o.IncludeExceptionDetails = true);

    _host = builder.Build();
    await _host.StartAsync();
    await _host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(CancellationToken.None);

    await BaselineSeed.WriteAsync(_host.Services);
    Executor = await _host.Services.GetRequestExecutorAsync();
  }

  /// <summary>Runs <paramref name="query"/> as a caller in <see cref="TENANT"/>, the way the scope middleware sets it.</summary>
  public async Task<IExecutionResult> ExecuteAsync(string query) {
    var accessor = Services.GetRequiredService<IScopeContextAccessor>();
    var previous = accessor.Current;
    accessor.Current = CallerIn(TENANT, shouldPropagate: false);
    try {
      return await Executor.ExecuteAsync(query);
    } finally {
      accessor.Current = previous;
    }
  }

  /// <summary>A caller in <paramref name="tenant"/>, as the scope middleware establishes one.</summary>
  public static IScopeContext CallerIn(string tenant, bool shouldPropagate) =>
    new ImmutableScopeContext(new SecurityExtraction {
      Scope = new PerspectiveScope { TenantId = tenant },
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = new Dictionary<string, string>(),
      Source = "Baseline",
    }, shouldPropagate);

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
    GC.SuppressFinalize(this);
  }

  /// <summary>How often the host's replacement of the orders lens query was read.</summary>
  public int OrderLensQueryReads => _host!.Services.GetRequiredService<ReplacedLensQueryReads>().Count;

  // The host replaces the lens query Whizbang registers for one model with its own (#3166): the orders lens passes its
  // query through, so it reads through the replacement, and no engine may skip it.
  private static void _replaceOrderLensQuery(IServiceCollection services) {
    var whizbangs = services.Last(d => d.ServiceType == typeof(ILensQuery<OrderReadModel>));
    services.Remove(whizbangs);
    services.AddSingleton<ReplacedLensQueryReads>();
    services.AddTransient<ILensQuery<OrderReadModel>>(sp => new ReplacedOrderLensQuery(
      (ILensQuery<OrderReadModel>)whizbangs.ImplementationFactory!(sp), sp.GetRequiredService<ReplacedLensQueryReads>()));
  }

  // Each lens interface is answered by the model's registered lens query, as an application's lens class does.
  private static void _addLenses(IServiceCollection services) {
    services.AddScoped<IScalarItemLens, ScalarItemLens>();
    services.AddScoped<ICountedItemLens, CountedItemLens>();
    services.AddScoped<IShapeItemLens, ShapeItemLens>();
    services.AddScoped<IDictionaryItemLens, DictionaryItemLens>();
    services.AddScoped<IPolymorphicItemLens, PolymorphicItemLens>();
    services.AddScoped<IVectorItemLens, VectorItemLens>();
    services.AddScoped<IPhysicalExtractedItemLens, PhysicalExtractedItemLens>();
    services.AddScoped<IPhysicalSplitItemLens, PhysicalSplitItemLens>();
    services.AddScoped<IProtectedItemLens, ProtectedItemLens>();
    services.AddScoped<IOrderLens, OrderLens>();
    services.AddScoped<IProductLens, ProductLens>();
    services.AddScoped<IFilterOnlyLens, FilterOnlyLens>();
    services.AddScoped<ICatalogProductLens, CatalogProductLens>();
    services.AddScoped<ICatalogInventoryLens, CatalogInventoryLens>();
  }
}

/// <summary>The baseline service on Entity Framework Core's LINQ pipeline, as generated lens fields ran before #3166.</summary>
public sealed class EFCoreEngineBaselineHost() : BaselineHost(QueryEngine.EFCore);

/// <summary>The baseline service on Whizbang's SQL engine (#3166).</summary>
public sealed class SqlEngineBaselineHost() : BaselineHost(QueryEngine.WhizbangSql);
