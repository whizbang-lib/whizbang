// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Issue #2686: a promoted field whose declared <c>ColumnName</c> has upper-case letters (<c>OrderTotal</c>) is stored
/// by PostgreSQL folded to lower case, and the EF model maps that same folded column, so the declared case never
/// matters. Against PostgreSQL, through the generated runner and the model: the schema creates and re-creates the
/// columns, their indexes and their checks, the runner writes them, and a query filters and sorts on them, for a
/// model kept in both places and for a Split model whose columns are the only copy.
/// </summary>
/// <docs>fundamentals/perspectives/physical-fields#column-names</docs>
[Category("Integration")]
[Category("Shard1")]
public class MixedCaseColumnsTests {
  private const string TABLE = "wh_per_mixed_case_columns";
  private const string SPLIT_TABLE = "wh_per_mixed_case_split";

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("mixed_cols");
    _databaseName = database.Name;
    _connectionString = database.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(_connectionString));
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private MixedCaseColumnsDbContext _context() => new(
    new DbContextOptionsBuilder<MixedCaseColumnsDbContext>()
      .UseNpgsql(_connectionString)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private async Task _initializeAsync() {
    await using var context = _context();
    await context.EnsureWhizbangDatabaseInitializedAsync();
  }

  private async Task<Dictionary<string, string>> _rowsAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    var rows = new Dictionary<string, string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows[reader.GetString(0)] = reader.GetString(1);
    }
    return rows;
  }

  private Task<Dictionary<string, string>> _columnsAsync(string table) => _rowsAsync(
    $"SELECT column_name, data_type FROM information_schema.columns WHERE table_name = '{table}'");

  private Task<Dictionary<string, string>> _indexesAsync(string table) => _rowsAsync(
    $"SELECT indexname, indexdef FROM pg_indexes WHERE tablename = '{table}'");

  private static MessageEnvelope<MixedCaseColumnsNoted> _noted(Guid id, int total, string customer) => new() {
    MessageId = MessageId.New(),
    Payload = new MixedCaseColumnsNoted { Id = id, Total = total, Customer = customer },
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    Hops = []
  };

  private static (ServiceProvider Provider, IServiceScopeFactory Scopes) _services<TPerspective>() where TPerspective : class {
    var services = new ServiceCollection();
    services.AddTransient<TPerspective>();
    services.AddLogging();
    var provider = services.BuildServiceProvider();
    return (provider, provider.GetRequiredService<IServiceScopeFactory>());
  }

  /// <summary>Applies one event per stream through the generated runners of both models.</summary>
  private async Task _projectAsync(params (Guid Id, int Total, string Customer)[] rows) {
    var (provider, scopes) = _services<MixedCaseColumnsProjection>();
    var (splitProvider, splitScopes) = _services<MixedCaseSplitProjection>();
    await using (provider)
    await using (splitProvider) {
      foreach (var (id, total, customer) in rows) {
        var eventStore = new InMemoryEventStore();
        await eventStore.AppendAsync(id, _noted(id, total, customer));

        await using (var context = _context()) {
          var runner = new MixedCaseColumnsProjectionRunner(provider,
            provider.GetRequiredService<ILogger<MixedCaseColumnsProjectionRunner>>(), eventStore,
            new EFCorePostgresPerspectiveStore<MixedCaseColumnsModel>(context, TABLE), scopes);
          var result = await runner.RunAsync(id, TABLE, null, CancellationToken.None);
          await Assert.That(result.EventsProcessed).IsEqualTo(1);
        }

        await using (var context = _context()) {
          var runner = new MixedCaseSplitProjectionRunner(splitProvider,
            splitProvider.GetRequiredService<ILogger<MixedCaseSplitProjectionRunner>>(), eventStore,
            new EFCorePostgresPerspectiveStore<MixedCaseSplitModel>(context, SPLIT_TABLE), splitScopes);
          var result = await runner.RunAsync(id, SPLIT_TABLE, null, CancellationToken.None);
          await Assert.That(result.EventsProcessed).IsEqualTo(1);
        }
      }
    }
  }

  /// <summary>
  /// The schema creates each column under its folded name, with its index and its length check, and a second start
  /// finds them all and changes nothing: the length check's guard looks its constraint up by the name PostgreSQL
  /// stored, so it does not try to add it again.
  /// </summary>
  [Test]
  public async Task TheSchema_CreatesTheFoldedColumns_AndASecondStartSucceedsAsync() {
    await _initializeAsync();
    await _initializeAsync();

    var columns = await _columnsAsync(TABLE);
    await Assert.That(columns.ContainsKey("ordertotal")).IsTrue();
    await Assert.That(columns.ContainsKey("customername")).IsTrue();
    var split = await _columnsAsync(SPLIT_TABLE);
    await Assert.That(split.ContainsKey("lanecode")).IsTrue();
    await Assert.That(split.ContainsKey("rankvalue")).IsTrue();

    await Assert.That((await _indexesAsync(TABLE)).Values.Any(d => d.Contains("btree (ordertotal)", StringComparison.Ordinal))).IsTrue();
    await Assert.That((await _indexesAsync(SPLIT_TABLE)).Values.Any(d => d.Contains("btree (lanecode)", StringComparison.Ordinal))).IsTrue();
    var checks = await _rowsAsync(
      $"SELECT conname, pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = '{TABLE}'::regclass AND contype = 'c'");
    await Assert.That(checks.Count(c => c.Value.Contains("length(customername) <= 40", StringComparison.Ordinal))).IsEqualTo(1);
  }

  /// <summary>The runner writes the columns through the model, and the model reads them back.</summary>
  [Test]
  public async Task TheRunner_WritesTheColumns_AndTheModelReadsThemAsync() {
    await _initializeAsync();
    var id = Guid.CreateVersion7();

    await _projectAsync((id, 7, "acme"));

    var stored = await _rowsAsync($"SELECT customername, ordertotal::text FROM {TABLE}");
    await Assert.That(stored["acme"]).IsEqualTo("7");
    var splitStored = await _rowsAsync($"SELECT lanecode, rankvalue::text FROM {SPLIT_TABLE}");
    await Assert.That(splitStored["acme"]).IsEqualTo("7");

    await using var context = _context();
    var model = await new EFCorePostgresPerspectiveStore<MixedCaseColumnsModel>(context, TABLE).GetByStreamIdAsync(id);
    await Assert.That(model!.Total).IsEqualTo(7);
    await Assert.That(model.Customer).IsEqualTo("acme");
    var splitModel = await new EFCorePostgresPerspectiveStore<MixedCaseSplitModel>(context, SPLIT_TABLE).GetByStreamIdAsync(id);
    await Assert.That(splitModel!.Lane).IsEqualTo("acme")
      .Because("a Split field lives only in its column, so the read has to find the folded column");
    await Assert.That(splitModel.Rank).IsEqualTo(7);
  }

  /// <summary>
  /// A query filters and sorts on the mixed-case columns, routed to the folded column by the registration the
  /// application's <c>WithEFCore</c> call runs.
  /// </summary>
  [Test]
  public async Task AQuery_FiltersAndSortsOnTheColumnsAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<MixedCaseColumnsDbContext>().WithDriver.Postgres;
    await Assert.That(PhysicalFieldRegistry.TryGetMapping(typeof(MixedCaseSplitModel), nameof(MixedCaseSplitModel.Rank), out var mapping))
      .IsTrue();
    await Assert.That(mapping.ColumnName).IsEqualTo("rankvalue");
    await _initializeAsync();
    var (low, high, middle) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _projectAsync((low, 3, "c"), (high, 9, "a"), (middle, 5, "b"));

    await using var context = _context();
    var byTotal = await context.Set<PerspectiveRow<MixedCaseColumnsModel>>().AsNoTracking()
      .Where(r => r.Data.Total > 3)
      .OrderByDescending(r => r.Data.Total)
      .Select(r => r.Id)
      .ToListAsync();
    await Assert.That(byTotal).IsEquivalentTo(new[] { high, middle }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

    var byLane = await context.Set<PerspectiveRow<MixedCaseSplitModel>>().AsNoTracking()
      .Where(r => r.Data.Rank >= 5)
      .OrderBy(r => r.Data.Lane)
      .Select(r => r.Id)
      .ToListAsync();
    await Assert.That(byLane).IsEquivalentTo(new[] { high, middle }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a Split model's values are only in its columns, so the filter and the sort read the folded columns");

    var byRank = await context.Set<PerspectiveRow<MixedCaseSplitModel>>().AsNoTracking()
      .Where(r => r.Data.Lane != "a")
      .OrderBy(r => r.Data.Rank)
      .Select(r => r.Id)
      .ToListAsync();
    await Assert.That(byRank).IsEquivalentTo(new[] { low, middle }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }
}
