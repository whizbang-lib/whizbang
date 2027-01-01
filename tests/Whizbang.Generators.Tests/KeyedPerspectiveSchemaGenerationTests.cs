// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A keyed model's table (#3013): the row-key parts are NOT NULL columns, the primary key is the stream (<c>id</c>) then
/// the parts in <c>[RowKey]</c> order, the Entity Framework key matches it, and the model gets its keyed store and its
/// typed lookups.
/// </summary>
/// <remarks>
/// The generated SQL is embedded in a C# verbatim string, so each double quote of a quoted identifier appears doubled
/// in the generated source.
/// </remarks>
/// <tests>Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</tests>
/// <tests>Whizbang.Data.EFCore.Postgres.Generators/EFCorePerspectiveConfigurationGenerator.cs</tests>
/// <docs>fundamentals/perspectives/keyed-perspectives#model</docs>
[Category("Generators")]
[Category("KeyedPerspectives")]
public class KeyedPerspectiveSchemaGenerationTests {
  private const string MODEL = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp.Cells;

    public sealed record CellWritten(Guid LevelId, Guid CriterionId, string Content) : IEvent;

    public sealed record LevelCell {
      [StreamId] public Guid OwnerId { get; init; }
      [RowKey(Order = 2)] public Guid CriterionId { get; init; }
      [RowKey(Order = 1)] public Guid LevelId { get; init; }
      public string Content { get; init; } = "";
    }

    public sealed class LevelCells : IRouteOne<LevelCell, CellWritten> {
      public (Guid LevelId, Guid CriterionId) RowKey(CellWritten e) => (e.LevelId, e.CriterionId);
      public LevelCell Apply(LevelCell current, CellWritten e) => current with { Content = e.Content };
    }

    public record Plain {
      [StreamId] public Guid Id { get; init; }
    }

    public enum SlotKind { Morning = 1, Evening = 2 }

    public readonly record struct SeatId(Guid Value) {
      public static SeatId From(Guid value) => new(value);
    }

    public sealed record SeatUsed(Guid SeatId, SlotKind Kind) : IEvent;

    [WhizbangId]
    public readonly partial struct TicketId;

    public sealed record Ticket {
      [StreamId] public Guid OwnerId { get; init; }
      [RowKey(Order = 1)] public TicketId TicketId { get; init; }
    }

    public sealed class Tickets : IRouteMany<Ticket, SeatUsed> {
      public RowsChange<Ticket> Change(SeatUsed e) => RowsChange.Delete<Ticket>(r => true);
    }

    public sealed record Seat {
      [StreamId] public Guid OwnerId { get; init; }
      [RowKey(Order = 1)] public SeatId SeatId { get; init; }
      [RowKey(Order = 2)] public SlotKind Kind { get; init; }
    }

    public sealed class Seats : IRouteOne<Seat, SeatUsed> {
      public static (SeatId SeatId, SlotKind Kind) RowKey(SeatUsed e) => (SeatId.From(e.SeatId), e.Kind);
      public Seat Apply(Seat current, SeatUsed e) => current;
    }

    public class PlainProjection : IPerspectiveFor<Plain, CellWritten> {
      public Plain Apply(Plain currentData, CellWritten @event) => currentData;
    }

    [WhizbangDbContext]
    public class CellsDbContext : DbContext {
      public CellsDbContext(DbContextOptions<CellsDbContext> options) : base(options) { }
    }
    """;

  private static async Task<GeneratorResult> _registrationAsync() =>
    await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);

  private static async Task<string> _schemaAsync() =>
    (await _registrationAsync()).GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();

  [Test]
  public async Task Schema_AKeyedModel_HasTheStreamThenTheRowKeyPartsAsItsPrimaryKeyAsync() {
    var schema = (await _schemaAsync()).Replace("\r\n", "\n");

    var table = schema[schema.IndexOf("wh_per_level_cell__store (", StringComparison.Ordinal)..];
    await Assert.That(table).StartsWith("wh_per_level_cell__store (\n  id UUID NOT NULL,\n")
      .Because("the stream column leads a composite key instead of being the key");
    await Assert.That(schema).Contains("\"\"criterion_id\"\" UUID NOT NULL,");
    await Assert.That(schema).Contains("\"\"level_id\"\" UUID NOT NULL,");
    await Assert.That(schema).Contains("  PRIMARY KEY (id, \"\"level_id\"\", \"\"criterion_id\"\")\n);")
      .Because("the key parts follow their [RowKey] order, not their declaration order");
  }

  [Test]
  public async Task Schema_AStronglyTypedIdAndAnEnumPart_AreStoredAsTheirScalarsAsync() {
    var schema = (await _schemaAsync()).Replace("\r\n", "\n");
    var registration = string.Concat((await _registrationAsync()).GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(schema).Contains("\"\"seat_id\"\" UUID NOT NULL,").Because("a strongly typed id is stored as the Guid it wraps");
    await Assert.That(schema).Contains("\"\"kind\"\" INTEGER NOT NULL,").Because("an enumeration is stored as its underlying number");
    await Assert.That(schema).Contains("  PRIMARY KEY (id, \"\"seat_id\"\", \"\"kind\"\")\n);");
    await Assert.That(schema).Contains("\"\"ticket_id\"\" UUID NOT NULL,").Because("a [WhizbangId] is a strongly typed id over a Guid");
    await Assert.That(registration).Contains("new global::System.Type[] { typeof(global::TestApp.Cells.SeatId), typeof(global::TestApp.Cells.SlotKind) },");
    await Assert.That(registration).Contains(
      "new global::System.Func<object, object>?[] { static k => (object)((global::TestApp.Cells.SeatId)k).Value, static k => (object)(global::System.Int32)(global::TestApp.Cells.SlotKind)k }));");
  }

  [Test]
  public async Task Configuration_AStronglyTypedIdPart_ConvertsThroughValueAndFromAsync() {
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorAsync(MODEL);
    var configuration = string.Concat(result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(configuration).Contains(".HasConversion(id => id.Value, value => global::TestApp.Cells.SeatId.From(value));");
    await Assert.That(configuration).Contains(".HasConversion<global::System.Int32>();");
  }

  /// <summary>
  /// #3063: a keyed model keeps no lives, by design. Its rows are the items of a collection the stream holds, each
  /// addressed by the stream and its row key; a keyed delete (<c>RowsChange.Delete</c>) removes an item from that
  /// collection, which is not deleting the record, so there is no deleted record to keep
  /// (fundamentals/perspectives/keyed-perspectives#deleted-rows). Its table has no life columns.
  /// </summary>
  [Test]
  public async Task Schema_AKeyedModel_KeepsNoLives_ItsTableHasNoLifeColumnsAsync() {
    var schema = (await _schemaAsync()).Replace("\r\n", "\n");

    var start = schema.IndexOf("wh_per_level_cell__store (", StringComparison.Ordinal);
    var table = schema[start..schema.IndexOf(");", start, StringComparison.Ordinal)];
    await Assert.That(table).DoesNotContain("deleted_id");
    await Assert.That(table).DoesNotContain("deleted_at");
  }

  [Test]
  public async Task Schema_AnOrdinaryModel_IsKeyedByItsStreamAndItsRecordsLifeAsync() {
    var schema = (await _schemaAsync()).Replace("\r\n", "\n");

    await Assert.That(schema).Contains(
      "wh_per_plain__store (\n  id UUID NOT NULL,\n  deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',\n  deleted_at TIMESTAMPTZ,");
    await Assert.That(schema).Contains("  PRIMARY KEY (id, deleted_id)\n);").Because("#3063: a stream's records are keyed by their life");
  }

  [Test]
  public async Task Registration_AKeyedModel_RegistersItsKeyedStoreWithTheKeyColumnsAsync() {
    var result = await _registrationAsync();
    var registration = string.Concat(result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(registration).Contains(
      "services.AddScoped<global::Whizbang.Core.Perspectives.IKeyedPerspectiveStore<global::TestApp.Cells.LevelCell>>(sp =>");
    await Assert.That(registration).Contains(
      "new global::Whizbang.Data.EFCore.Postgres.EFCorePostgresKeyedPerspectiveStore<global::TestApp.Cells.LevelCell>(");
    await Assert.That(registration).Contains("\"wh_per_level_cell__store\", new string[] { \"level_id\", \"criterion_id\" }, upsertStrategy,");
    await Assert.That(registration).Contains("new global::System.Type[] { typeof(global::System.Guid), typeof(global::System.Guid) },");
    await Assert.That(registration).Contains("new global::System.Func<object, object>?[] { null, null }));");
    await Assert.That(registration).DoesNotContain("IKeyedPerspectiveStore<global::TestApp.Cells.Plain>");
  }

  [Test]
  public async Task Lookups_AKeyedModel_GetsTypedLookupsByStreamAndByFullKeyAsync() {
    var result = await _registrationAsync();
    var lookups = result.GeneratedSources.Single(s => s.HintName.Contains("LevelCellKeyedLookups")).SourceText.ToString();

    await Assert.That(lookups).Contains("namespace TestApp.Cells;");
    await Assert.That(lookups).Contains(
      "this global::Whizbang.Core.Perspectives.IKeyedPerspectiveStore<global::TestApp.Cells.LevelCell> store, global::System.Guid @ownerId, global::System.Guid @levelId, global::System.Guid @criterionId,");
    await Assert.That(lookups).Contains("store.GetAsync(@ownerId, new global::Whizbang.Core.Perspectives.KeyedRowKey(@levelId, @criterionId), cancellationToken);");
    await Assert.That(lookups).Contains("r => r.Id == @ownerId && r.Data.LevelId == @levelId && r.Data.CriterionId == @criterionId");
    await Assert.That(lookups).Contains("ListAsync(");
    await Assert.That(result.GeneratedSources.Any(s => s.HintName.Contains("PlainKeyedLookups"))).IsFalse();
  }

  [Test]
  public async Task Configuration_AKeyedModel_IsKeyedByTheStreamAndTheRowKeyColumnsAsync() {
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync(MODEL);
    var config = result.GeneratedSources.First(s => s.HintName == "WhizbangModelBuilderExtensions.g.cs").SourceText.ToString();
    var cell = config[config.IndexOf("PerspectiveRow<global::TestApp.Cells.LevelCell>>", StringComparison.Ordinal)..];
    cell = cell[..(cell.IndexOf("entity.HasKey(\"Id\"", StringComparison.Ordinal) + 60)];

    await Assert.That(cell).Contains("entity.Property<global::System.Guid>(\"level_id\")");
    await Assert.That(cell).Contains("entity.HasKey(\"Id\", \"level_id\", \"criterion_id\");");
    await Assert.That(cell).DoesNotContain("entity.HasKey(e => e.Id);");
    await Assert.That(config).Contains("entity.HasKey(\"Id\", \"StorageOnlyLifeKey\");")
      .Because("the ordinary model is keyed by its stream and its record's life (#3063)");
    await Assert.That(config).Contains(
      "entity.Property(e => e.StorageOnlyLifeKey).HasColumnName(\"deleted_id\")"
      + ".UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);")
      .Because("the life is a property reached through its accessor, so native AOT can map it (#3319)");
    await Assert.That(config).DoesNotContain("_deletedId").Because("the row has no such field any more");
  }
}
