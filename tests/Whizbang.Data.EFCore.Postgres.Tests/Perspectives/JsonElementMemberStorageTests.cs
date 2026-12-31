// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>A cell of <see cref="JsonElementMemberModel"/> whose value's shape varies by row.</summary>
public record JsonElementMemberCell {
  public required Guid FieldId { get; init; }
  public JsonElement? Value { get; init; }
}

/// <summary>A nested object holding a JSON value.</summary>
public class JsonElementMemberSection {
  public string Title { get; set; } = string.Empty;
  public JsonElement? Settings { get; set; }
}

/// <summary>A perspective model holding JSON values as an author writes them, at every depth a document has.</summary>
[SuppressIndexAdvisory("storage fixture; rows are read back to see exactly what the mapping wrote")]
public class JsonElementMemberModel {
  [StreamId]
  public Guid Id { get; set; }

  /// <summary>A value every row has.</summary>
  public JsonElement Payload { get; set; }

  /// <summary>A value some rows have.</summary>
  public JsonElement? Extra { get; set; }

  /// <summary>A value inside a nested object.</summary>
  public JsonElementMemberSection Section { get; set; } = new();

  /// <summary>A value inside each element of a collection of records.</summary>
  public List<JsonElementMemberCell> Cells { get; set; } = [];
}

public record JsonElementMemberNoted([property: StreamId] Guid Id) : IEvent;

/// <summary>Makes <see cref="JsonElementMemberModel"/> a perspective model, so the generators treat it as a consumer's.</summary>
[WhizbangPerspective("json-element-members")]
public class JsonElementMemberProjection : IPerspectiveFor<JsonElementMemberModel, JsonElementMemberNoted> {
  public JsonElementMemberModel Apply(JsonElementMemberModel currentData, JsonElementMemberNoted eventData) => currentData;
}

/// <summary>
/// #3210: a <see cref="JsonElement"/> member of a perspective model is stored as the JSON value it holds and read back
/// as one, required or nullable, nested and inside a collection of records. Entity
/// Framework read such a member as a string and could not turn it into a value, so every query over the model threw.
/// </summary>
/// <docs>fundamentals/perspectives/dictionary-members#json-values</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/JsonElementMemberConvention.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class JsonElementMemberStorageTests {
  private const string TABLE = "wh_per_json_element_member";

  private static readonly DateTime _at = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
  private static readonly Guid _dayField = Guid.Parse("0190f0a0-0000-7000-8000-000000000001");
  private static readonly Guid _listField = Guid.Parse("0190f0a0-0000-7000-8000-000000000002");
  private static readonly Guid _emptyField = Guid.Parse("0190f0a0-0000-7000-8000-000000000003");

  // Every token kind a value can hold, a string the writers escape included.
  private const string PAYLOAD = """{"text":"a \"quoted\" < é","number":12.50,"big":12345678901234567890,"yes":true,"no":false,"none":null,"list":[1,[2,{"deep":[]}],{}]}""";

  private sealed class JsonElementDbContext(DbContextOptions<JsonElementDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<JsonElementMemberModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        // No JSON member is named here: the generated configuration does not name one either.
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
    }
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("json_element")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    await _executeAsync($"""
      CREATE TABLE {TABLE} (
        id uuid PRIMARY KEY,
        created_at timestamptz NOT NULL,
        updated_at timestamptz NOT NULL,
        version integer NOT NULL,
        data jsonb NOT NULL,
        metadata jsonb NOT NULL,
        scope jsonb NOT NULL
      );
      """);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private JsonElementDbContext _context() => new(new DbContextOptionsBuilder<JsonElementDbContext>()
    .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions())
    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
    .Options);

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<string> _scalarAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    // A SQL NULL comes back as DBNull, whose text is empty: named, so an assertion about a null cannot pass on "".
    return await command.ExecuteScalarAsync() is { } value and not DBNull ? value.ToString() ?? "<null>" : "<null>";
  }

  private static JsonElement _json(string json) {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static JsonElementMemberModel _model(Guid id) => new() {
    Id = id,
    Payload = _json(PAYLOAD),
    Extra = _json("12.50"),
    Section = new JsonElementMemberSection { Title = "top", Settings = _json("""{"a":[1,2]}""") },
    Cells = [
      new JsonElementMemberCell { FieldId = _dayField, Value = _json("\"2026-03-04\"") },
      new JsonElementMemberCell { FieldId = _listField, Value = _json("[1,2,3]") },
      new JsonElementMemberCell { FieldId = _emptyField, Value = null },
    ],
  };

  private static PerspectiveRow<JsonElementMemberModel> _row(JsonElementMemberModel model) => new() {
    Id = model.Id,
    Data = model,
    Metadata = new PerspectiveMetadata(),
    Scope = new PerspectiveScope(),
    CreatedAt = _at,
    UpdatedAt = _at,
    Version = 1,
  };

  private async Task<Guid> _seedThroughEntityFrameworkAsync(JsonElementMemberModel model) {
    await using var context = _context();
    context.Add(_row(model));
    await context.SaveChangesAsync();
    return model.Id;
  }

  /// <summary>Writes the document as the atomic upsert does, with the serializer.</summary>
  private async Task<Guid> _seedThroughTheSerializerAsync(JsonElementMemberModel model) {
    await _insertAsync(model.Id, PerspectiveDocumentSerialization.Serialize(model));
    return model.Id;
  }

  private async Task _insertAsync(Guid id, string document) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand($$"""
      INSERT INTO {{TABLE}} (id, created_at, updated_at, version, data, metadata, scope)
      VALUES (@id, now(), now(), 1, @data::jsonb, '{}', '{}');
      """, db);
    command.Parameters.AddWithValue(nameof(id), id);
    command.Parameters.AddWithValue("data", document);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<JsonElementMemberModel> _readAsync(Guid id) {
    await using var context = _context();
    return (await context.Set<PerspectiveRow<JsonElementMemberModel>>().AsNoTracking().SingleAsync(r => r.Id == id)).Data;
  }

  private static bool _same(JsonElement? read, string expected) =>
    read is { } value && JsonElement.DeepEquals(value, _json(expected));

  private static async Task _assertSameAsSeededAsync(JsonElementMemberModel read) {
    await Assert.That(_same(read.Payload, PAYLOAD)).IsTrue().Because(read.Payload.GetRawText());
    await Assert.That(_same(read.Extra, "12.50")).IsTrue();
    await Assert.That(_same(read.Section.Settings, """{"a":[1,2]}""")).IsTrue();
    await Assert.That(read.Cells).Count().IsEqualTo(3);
    await Assert.That(_same(read.Cells[0].Value, "\"2026-03-04\"")).IsTrue();
    await Assert.That(_same(read.Cells[1].Value, "[1,2,3]")).IsTrue();
    await Assert.That(read.Cells[2].Value).IsNull();
  }

  /// <summary>What the serializer wrote, the writer the perspective store uses, reads back whole.</summary>
  [Test]
  public async Task WhatTheSerializerWrote_ReadsBackAsync() {
    var id = await _seedThroughTheSerializerAsync(_model(TrackedGuid.New()));

    await _assertSameAsSeededAsync(await _readAsync(id));
  }

  /// <summary>Both writers store the same document, each member as the JSON value it holds.</summary>
  [Test]
  public async Task TheSerializerAndEntityFramework_StoreTheSameNativeJsonAsync() {
    var stjId = await _seedThroughTheSerializerAsync(_model(TrackedGuid.New()));
    var efId = await _seedThroughEntityFrameworkAsync(_model(TrackedGuid.New()));

    // The serializer leaves out a member that is null and Entity Framework writes it, for a member of any type.
    await Assert.That(await _scalarAsync($"SELECT jsonb_strip_nulls(data - 'Id')::text FROM {TABLE} WHERE id = '{efId}'"))
      .IsEqualTo(await _scalarAsync($"SELECT jsonb_strip_nulls(data - 'Id')::text FROM {TABLE} WHERE id = '{stjId}'"));
    await Assert.That(await _scalarAsync($"SELECT (data -> 'Payload')::text FROM {TABLE} WHERE id = '{efId}'"))
      .IsEqualTo(await _scalarAsync($"SELECT (data -> 'Payload')::text FROM {TABLE} WHERE id = '{stjId}'"))
      .Because("a null inside the value is part of it, and both keep it");
    await Assert.That(await _scalarAsync($"SELECT jsonb_typeof(data #> '{{Cells,1,Value}}') FROM {TABLE} WHERE id = '{efId}'"))
      .IsEqualTo("array").Because("PostgreSQL can read inside it");
    await _assertSameAsSeededAsync(await _readAsync(efId));
  }

  /// <summary>
  /// A nullable member reads null when the document holds a JSON null or no key at all; a required one keeps the JSON
  /// null as the value it is.
  /// </summary>
  [Test]
  public async Task AMissingOrNullMember_ReadsAsTheSerializerReadsItAsync() {
    var id = (Guid)TrackedGuid.New();
    await _insertAsync(id, $$"""
      {"Id":"{{id}}","Payload":null,"Extra":null,"Section":{"Title":"t"},"Cells":[{"FieldId":"{{_dayField}}"}]}
      """);

    var read = await _readAsync(id);

    await Assert.That(read.Payload.ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(read.Extra).IsNull();
    await Assert.That(read.Section.Settings).IsNull();
    await Assert.That(read.Cells[0].Value).IsNull();
  }

  /// <summary>
  /// A value longer than the buffer Entity Framework reads a document through is read whole, wherever the buffer ends.
  /// </summary>
  [Test]
  public async Task AValueLargerThanTheReadBuffer_ReadsBackAsync() {
    var longList = "[" + string.Join(",", Enumerable.Range(0, 40_000).Select(i => $"\"value-{i}\"")) + "]";
    var model = _model(TrackedGuid.New());
    model.Extra = _json(longList);
    var id = await _seedThroughTheSerializerAsync(model);

    var read = await _readAsync(id);

    await Assert.That(_same(read.Extra, longList)).IsTrue();
    await Assert.That(_same(read.Section.Settings, """{"a":[1,2]}""")).IsTrue().Because("the members after it are read in place");
  }

  /// <summary>A model holding a JSON value is filtered on its other members, and the value projected on its own.</summary>
  [Test]
  public async Task AFilterOnAnotherMember_AndAProjectionOfTheValue_WorkAsync() {
    var id = await _seedThroughTheSerializerAsync(_model(TrackedGuid.New()));
    await using var context = _context();

    var filtered = await context.Set<PerspectiveRow<JsonElementMemberModel>>().AsNoTracking()
      .Where(r => r.Data.Section.Title == "top").ToListAsync();
    var projected = await context.Set<PerspectiveRow<JsonElementMemberModel>>().AsNoTracking()
      .Where(r => r.Id == id).Select(r => new { r.Data.Payload, r.Data.Extra }).SingleAsync();

    await Assert.That(filtered).Count().IsEqualTo(1);
    await Assert.That(_same(projected.Payload, PAYLOAD)).IsTrue();
    await Assert.That(_same(projected.Extra, "12.50")).IsTrue();
  }
}
