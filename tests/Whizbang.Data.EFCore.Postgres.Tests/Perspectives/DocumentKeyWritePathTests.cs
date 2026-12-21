// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The atomic upsert of a perspective whose two writers disagree on a key: written under Entity Framework's keys by
/// default, so a read and a containment query find every value, and refused when the model opts out (#3139).
/// </summary>
/// <remarks>
/// The refusing context is configured by hand, without the Whizbang options extension, so the startup check never runs
/// and the write path's own refusal is what is under test.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/DocumentKeyAgreement.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DocumentKeyWritePathTests {
  private static readonly DateTime _stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

  private sealed class RefusingContext(DbContextOptions<RefusingContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.Renamed(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
    }
  }

  private sealed class DefaultContext(DbContextOptions<DefaultContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => DocumentKeyFixtures.Renamed(modelBuilder);
  }

  private sealed class AligningContext(DbContextOptions<AligningContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      DocumentKeyFixtures.Renamed(modelBuilder);
      modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
    }
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("document_keys")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;
    await _executeAsync($"""
      CREATE TABLE {DocumentKeyFixtures.TABLE} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL,
        scope jsonb NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, sys_created_at timestamptz,
        sys_updated_at timestamptz, version int NOT NULL)
      """);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<object?> _scalarAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    return await command.ExecuteScalarAsync();
  }

  // The aligned and default contexts carry the Whizbang options extension, as a turnkey context does: its conventions
  // read the canonical temporal form the atomic upsert writes, and store a nested object renamed by [JsonPropertyName]
  // under the attribute's key. The refusing one does not, so the write path's own refusal is what stops it (with the
  // extension, the model would already have failed when it was built).
  private TContext _context<TContext>(EntityFrameworkCommandCounter? counter = null) where TContext : DbContext {
    var builder = new DbContextOptionsBuilder<TContext>()
      .UseNpgsql(_connectionString, npgsql => {
        if (typeof(TContext) != typeof(RefusingContext)) {
          npgsql.UseWhizbangFunctions();
        }
      })
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (counter is not null) {
      builder.AddInterceptors(counter);
    }
    return (TContext)Activator.CreateInstance(typeof(TContext), builder.Options)!;
  }

  private static KeyModel _document() => new() {
    Title = "t",
    Note = "n",
    Inner = new KeyInner { City = "Springfield", Town = new KeyTown { Name = "Shelbyville" } },
    Address = new KeyAddress { Street = "Main" },
    Lines = [new KeyLine { Sku = "a", Package = new KeyAddress { Street = "Dock" } }],
  };

  private static PerspectiveMetadata _metadata() => new() { EventType = "KeyChanged", EventId = "e-1", Timestamp = _stamp };

  [Test]
  public async Task AnAtomicWrite_OfAModelThatOptsOut_AndWhoseWritersDisagree_IsRefused_AndWritesNothingAsync() {
    var id = (Guid)TrackedGuid.New();
    await using var context = _context<RefusingContext>();

    var refused = await Assert.That(async () => await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
      context, DocumentKeyFixtures.TABLE, id, _document(), _metadata(), new PerspectiveScope()))
      .Throws<DocumentKeyMismatchException>();

    await Assert.That(refused!.Message).Contains("Inner.Town (on KeyInner) is 'twn' to Entity Framework and 'Town' to the serializer",
      StringComparison.Ordinal);
    await Assert.That(await _scalarAsync($"SELECT count(*) FROM {DocumentKeyFixtures.TABLE}")).IsEqualTo(0L);
  }

  [Test]
  public async Task AnAtomicWrite_OfAnAlignedModel_StoresEntityFrameworksKeys_AndReadsAndQueriesFindThemAsync() =>
    await _writesEntityFrameworksKeysAsync<AligningContext>();

  [Test]
  public async Task AnAtomicWrite_OfAModelLeftAtTheDefault_StoresEntityFrameworksKeys_AndReadsAndQueriesFindThemAsync() =>
    await _writesEntityFrameworksKeysAsync<DefaultContext>();

  private async Task _writesEntityFrameworksKeysAsync<TContext>() where TContext : DbContext {
    var id = (Guid)TrackedGuid.New();
    var counter = new EntityFrameworkCommandCounter();
    await using (var context = _context<TContext>(counter)) {
      await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
        context, DocumentKeyFixtures.TABLE, id, _document(), _metadata(), new PerspectiveScope());
    }

    await Assert.That(counter.Created).IsEqualTo(0).Because("the write took the atomic statement, not Entity Framework's save");
    var data = JsonElement.Parse((string)(await _scalarAsync($"SELECT data::text FROM {DocumentKeyFixtures.TABLE} WHERE id = '{id}'"))!);
    await Assert.That(data.GetProperty("inr").GetProperty("twn").GetProperty("Name").GetString()).IsEqualTo("Shelbyville");
    // A nested object renamed by [JsonPropertyName] is the attribute's key to both writers.
    await Assert.That(data.GetProperty("adr").GetProperty("Street").GetString()).IsEqualTo("Main");
    await Assert.That(data.GetProperty("lns")[0].GetProperty("pkg").GetProperty("Street").GetString()).IsEqualTo("Dock");

    await using var read = _context<TContext>();
    var rows = read.Set<PerspectiveRow<KeyModel>>().AsNoTracking();
    var row = await rows.SingleAsync(r => r.Id == id);
    await Assert.That(row.Data.Inner.City).IsEqualTo("Springfield");
    await Assert.That(row.Data.Inner.Town.Name).IsEqualTo("Shelbyville");
    await Assert.That(row.Data.Address.Street).IsEqualTo("Main");
    await Assert.That(row.Data.Lines[0].Package.Street).IsEqualTo("Dock");
    await Assert.That(row.Data.Note).IsEqualTo("n");
    var town = "Shelbyville";
    await Assert.That(await rows.Where(r => r.Data.Inner.Town.Name == town).Select(r => r.Id).ToListAsync()).IsEquivalentTo([id]);
    var street = "Main";
    await Assert.That(await rows.Where(r => r.Data.Address.Street == street).Select(r => r.Id).ToListAsync()).IsEquivalentTo([id]);
  }
}
