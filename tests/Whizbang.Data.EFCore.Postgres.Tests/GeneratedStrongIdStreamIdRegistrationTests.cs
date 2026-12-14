// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A perspective model whose <c>[StreamId]</c> is a strongly-typed id, discovered by the EF Core generator like any
/// application's model. Its stream id is registered by the generated registration only (#3107): no test registers it.
/// </summary>
[SuppressIndexAdvisory("test fixture; its table is created by the test")]
public class GeneratedStrongIdOrderModel {
  [StreamId]
  public TestOrderId Id { get; init; }

  public string Title { get; init; } = string.Empty;
}

/// <summary>Sample event for <see cref="GeneratedStrongIdOrderPerspective"/>. Purely a discovery hook.</summary>
public record GeneratedStrongIdOrderCreatedEvent : IEvent {
  [StreamId]
  public required Guid Id { get; init; }
}

/// <summary>Binds <see cref="GeneratedStrongIdOrderModel"/> to the generator's discovery; it never runs here.</summary>
public class GeneratedStrongIdOrderPerspective : IPerspectiveFor<GeneratedStrongIdOrderModel, GeneratedStrongIdOrderCreatedEvent> {
  public GeneratedStrongIdOrderModel Apply(GeneratedStrongIdOrderModel currentData, GeneratedStrongIdOrderCreatedEvent @event) =>
    new() { Id = TestOrderId.From(@event.Id), Title = currentData.Title };
}

/// <summary>
/// The generated registration names a strongly-typed stream id (#3107), so a by-id read over the projected model is
/// planned on the primary key in an application, not only where a test registers the stream id by hand (#3097).
/// </summary>
/// <docs>fundamentals/perspectives/physical-fields#stream-id-strong-ids</docs>
[Category("Integration")]
[Category("Shard1")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "#1954: the [After(Test)] hook disposes them, the fixture's one teardown; a disposable fixture would be disposed by TUnit a second time.")]
public class GeneratedStrongIdStreamIdRegistrationTests {
  private const string TABLE = "wh_per_generated_strong_id_order_test";
  private const string SEEDED_AT = "'2026-01-01T00:00:00Z'";
  private const string STRING_FORM = "string form";
  private const string OBJECT_FORM = "object form";

  private static readonly Guid _stringFormId = new("018f2a6e-0000-7000-8000-000000000011");
  private static readonly Guid _objectFormId = new("018f2a6e-0000-7000-8000-000000000012");

  private string? _testDatabaseName;
  private NpgsqlDataSource? _dataSource;
  private OrderDbContext? _context;

  /// <summary>The model mapped as a generated context maps it: the id is a uuid scalar (#2518).</summary>
  private sealed class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<GeneratedStrongIdOrderModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      });
      global::Whizbang.Data.EFCore.Postgres.Perspectives.WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  [Before(Test)]
  public async Task SetupAsync() {
    // The generated registration, run as an application runs it: the module initializer registers the assembly's
    // callback, and the Postgres driver invokes it for the DbContext the model belongs to. Nothing here registers the
    // model's stream id by hand.
    GeneratedModelRegistration.Initialize();
    ModelRegistrationRegistry.InvokeRegistration(new ServiceCollection(), typeof(MinimalDbContext), new PostgresUpsertStrategy());

    await SharedPostgresContainer.InitializeAsync();
    _testDatabaseName = (await PerTestDatabaseFactory.CreateAsync("gen_strong_id")).Name;
    var connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _testDatabaseName,
      Timezone = "UTC",
      IncludeErrorDetail = true
    }.ConnectionString;
    _dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();
    _context = new OrderDbContext(new DbContextOptionsBuilder<OrderDbContext>()
      .UseNpgsql(_dataSource, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await connection.ExecuteAsync($$"""
      CREATE TABLE {{TABLE}} (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        version INTEGER NOT NULL
      );
      INSERT INTO {{TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_stringFormId}}', '{"Id": "{{_stringFormId}}", "Title": "{{STRING_FORM}}"}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_objectFormId}}', '{"Id": {"Value": "{{_objectFormId}}"}, "Title": "{{OBJECT_FORM}}"}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1);
      """);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_context != null) {
      await _context.DisposeAsync();
      _context = null;
    }

    if (_dataSource != null) {
      await _dataSource.DisposeAsync();
      _dataSource = null;
    }

    if (_testDatabaseName != null) {
      await PerTestDatabaseFactory.DropAsync(_testDatabaseName);
      _testDatabaseName = null;
    }
  }

  private IQueryable<GeneratedStrongIdOrderModel> _models() =>
    _context!.Set<PerspectiveRow<GeneratedStrongIdOrderModel>>().Select(r => r.Data).OrderBy(x => x.Id);

  [Test]
  public async Task GeneratedRegistration_NamesTheStrongIdStreamIdAsync() {
    await Assert.That(StreamIdRegistry.IsStreamIdProperty(typeof(GeneratedStrongIdOrderModel), nameof(GeneratedStrongIdOrderModel.Id))).IsTrue();
  }

  /// <summary>
  /// The shape a GraphQL list field with filtering produces is planned on the primary key, and finds its row in either
  /// stored form.
  /// </summary>
  [Test]
  public async Task ProjectedPointRead_PlansOnThePrimaryKey_AndFindsTheRowAsync() {
    var guid = _objectFormId;
    var query = _models().Where(x => x.Id == TestOrderId.From(guid));
    var command = query.CreateDbCommand();

    var plan = await _explainAsync(command);
    var titles = await query.Select(x => x.Title).ToListAsync();

    await Assert.That(plan).Contains($"{TABLE}_pkey");
    await Assert.That(plan).Contains("Index Cond: (id = ");
    await Assert.That(titles).IsEquivalentTo([OBJECT_FORM]);
  }

  /// <summary>The plan of a command with sequential scans off, so a table of two rows is planned as a large one would be.</summary>
  private async Task<string> _explainAsync(System.Data.Common.DbCommand command) {
    await using var connection = _dataSource!.CreateConnection();
    await connection.OpenAsync();
    await connection.ExecuteAsync("SET enable_seqscan = off");
    await using var explain = new NpgsqlCommand($"EXPLAIN {command.CommandText}", connection);
    foreach (NpgsqlParameter parameter in command.Parameters) {
      explain.Parameters.Add(parameter.Clone());
    }

    var lines = new List<string>();
    await using (var reader = await explain.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }

    return string.Join('\n', lines);
  }
}
