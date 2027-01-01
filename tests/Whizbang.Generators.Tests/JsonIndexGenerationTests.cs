// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;

namespace Whizbang.Generators.Tests;

/// <summary>
/// That a declared index on a JSON-only field reaches the schema and the runtime.
/// </summary>
/// <remarks>
/// <para>
/// The attribute is inert on its own. Two things have to be emitted for it to mean anything: the
/// index itself, in the schema the service creates at startup, and a registration telling the query
/// translation that the field carries one, so an equality filter keeps the extraction form instead of
/// being compiled into a containment test that sends the planner to the document index.
/// </para>
/// <para>
/// Both failures are silent. Without the index the field simply scans, as it did before anything was
/// declared. Without the registration the index exists and is never used, which is worse, because the
/// cost has been paid.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields</docs>
public class JsonIndexGenerationTests {
  // A perspective is discovered through IPerspectiveFor, and the schema is emitted for a DbContext
  // that opts in, so both are needed for the generator to produce anything at all.
  private const string MODEL = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record OrderPlaced : IEvent;

    public record OrderModel {
      [StreamId]
      public Guid OrderId { get; init; }

      [Indexed]
      public int Rank { get; init; }

      [Indexed(IndexKinds.Ordered | IndexKinds.Substring)]
      public string Title { get; init; } = string.Empty;

      public string Plain { get; init; } = string.Empty;
    }

    public class OrderPerspective : IPerspectiveFor<OrderModel, OrderPlaced> {
      public OrderModel Apply(OrderModel currentData, OrderPlaced eventData) => currentData;
    }

    [WhizbangDbContext]
    public class OrderDbContext : DbContext {
      public OrderDbContext(DbContextOptions<OrderDbContext> options) : base(options) { }
    }
    """;

  /// <summary>The btree over the extraction is created, with the cast the query produces.</summary>
  [Test]
  public async Task ABtreeIndexIsCreatedOverTheExtractionAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Rank')::integer)", StringComparison.Ordinal)
      .Because("an int is extracted as integer by the query, so the index has to be built on that "
        + "cast and not on a wider one that would hold the value equally well");
  }

  /// <summary>A text field is indexed without a cast, because the query compares it without one.</summary>
  [Test]
  public async Task ATextFieldIsIndexedWithoutACastAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("(data ->> 'Title')", StringComparison.Ordinal);
    await Assert.That(output).DoesNotContain("(data ->> 'Title')::", StringComparison.Ordinal)
      .Because("the extraction is already text and the comparison adds no cast, so neither may this");
  }

  /// <summary>
  /// A char is indexed over the character(1) cast of its extraction, the expression Entity Framework and a collective
  /// filter both compare it through (#2986).
  /// </summary>
  /// <remarks>
  /// A char is stored as the one-character string it is (#2954). Entity Framework compares it as <c>character(1)</c>,
  /// and so does the collective filter, so one index answers both. Declared on a char, and under a blanket declaration.
  /// </remarks>
  [Test]
  public async Task ACharIsIndexedOverItsCharacterCastAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Graded : IEvent;

      [IndexAllFields]
      public record GradeModel {
        [StreamId]
        public Guid GradeId { get; init; }

        [Indexed]
        public char Letter { get; init; }

        public char? Initial { get; init; }
      }

      public class GradePerspective : IPerspectiveFor<GradeModel, Graded> {
        public GradeModel Apply(GradeModel currentData, Graded eventData) => currentData;
      }

      [WhizbangDbContext]
      public class GradeDbContext : DbContext {
        public GradeDbContext(DbContextOptions<GradeDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Letter')::character(1))", StringComparison.Ordinal)
      .Because("a declared index on a char is built over the cast Entity Framework and the collective filter compare");
    await Assert.That(output).Contains("((data ->> 'Initial')::character(1))", StringComparison.Ordinal)
      .Because("a blanket declaration covers a nullable char like any other eligible member");
  }

  /// <summary>A trigram declaration creates a trigram index, which is a different method entirely.</summary>
  [Test]
  public async Task ATrigramIndexUsesGinWithTheTrigramOperatorClassAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("gin_trgm_ops", StringComparison.Ordinal)
      .Because("substring matching is answered by a trigram index and by nothing else here");
  }

  /// <summary>An undeclared field gets no index of its own.</summary>
  [Test]
  public async Task AnUndeclaredFieldIsNotIndexedAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).DoesNotContain("'Plain'", StringComparison.Ordinal)
      .Because("every index is write amplification, so an undeclared field pays for nothing");
  }

  /// <summary>
  /// The runtime is told, so the containment rewrite stands down and the index is actually used.
  /// </summary>
  [Test]
  public async Task TheRuntimeRegistrationIsEmittedAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("JsonIndexRegistry.Register", StringComparison.Ordinal)
      .Because("without this the index is created and never used, which is worse than not creating it");
    await Assert.That(output).Contains("\"Rank\"", StringComparison.Ordinal);
  }

  /// <summary>
  /// A model asking for every field gets every eligible one, and the date is now among them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The date is the interesting half, and it changed sides. Stored as a rendering it could not
  /// carry an index at all: the cast from text to a timestamp is stable, and PostgreSQL refuses to
  /// build an index over a stable expression, so a blanket declaration had to skip the field rather
  /// than emit a statement that failed at startup.
  /// </para>
  /// <para>
  /// Stored as a number it casts through bigint, which is immutable, so the same extraction is
  /// indexable and a blanket declaration covers it like anything else. Nothing about the index rules
  /// moved; the stored form did.
  /// </para>
  /// </remarks>
  [Test]
  public async Task IndexAllFieldsCoversTheEligibleFieldsOnlyAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      [IndexAllFields]
      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        public int Count { get; init; }
        public string Label { get; init; } = string.Empty;
        public DateTime OccurredAt { get; init; }
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Count')::integer)", StringComparison.Ordinal);
    await Assert.That(output).Contains("(data ->> 'Label')", StringComparison.Ordinal);
    await Assert.That(output).Contains("((data ->> 'OccurredAt')::bigint)", StringComparison.Ordinal)
      .Because("a date is stored as microseconds since the epoch now, and a bigint cast is "
        + "immutable, so the extraction PostgreSQL once refused is the one it indexes");
  }

  /// <summary>
  /// Every temporal kind indexes through the same eight-byte cast, because every kind stores in
  /// the same unit.
  /// </summary>
  /// <remarks>
  /// A date once indexed through a four-byte cast over a day count. That was a second unit with its
  /// own cast, and an index expression is the one place a unit is baked into the schema: changing it
  /// later is a rebuild. One cast for the family is what keeps a date comparable with an instant in
  /// the index as well as in the document.
  /// </remarks>
  [Test]
  public async Task EveryTemporalKindIndexesThroughTheSameCastAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Scheduled : IEvent;

      [IndexAllFields]
      public record ScheduleModel {
        [StreamId]
        public Guid ScheduleId { get; init; }

        public DateOnly Day { get; init; }
        public TimeOnly Clock { get; init; }
        public TimeSpan Elapsed { get; init; }
        public DateTimeOffset RecordedAt { get; init; }
      }

      public class SchedulePerspective : IPerspectiveFor<ScheduleModel, Scheduled> {
        public ScheduleModel Apply(ScheduleModel currentData, Scheduled eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ScheduleDbContext : DbContext {
        public ScheduleDbContext(DbContextOptions<ScheduleDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    foreach (var key in new[] { "Day", "Clock", "Elapsed", "RecordedAt" }) {
      await Assert.That(output).Contains($"((data ->> '{key}')::bigint)", StringComparison.Ordinal)
        .Because($"'{key}' stores in microseconds like every other kind, so it indexes through the "
          + "same cast");
    }
    await Assert.That(output).DoesNotContain("((data ->> 'Day')::integer)", StringComparison.Ordinal)
      .Because("a four-byte cast over a date is the day-count unit surviving in the schema");
  }

  /// <summary>
  /// A date's index takes a new name for its new cast, and the index built over the old cast is
  /// dropped, because an index whose expression changed under the same name is never rebuilt.
  /// </summary>
  /// <remarks>
  /// <c>CREATE INDEX IF NOT EXISTS</c> matches by name alone. Left under its old name, a date's index
  /// would keep casting a microsecond count through <c>integer</c>, which overflows on the first
  /// insert. The drop is idempotent and cheap once the old index is gone; the create is a no-op once
  /// the new one exists. Only a date carries this, because only a date's cast changed.
  /// </remarks>
  [Test]
  public async Task ADateIndexIsRenamedForItsNewCastAndTheOldOneDroppedAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Scheduled : IEvent;

      [IndexAllFields]
      public record ScheduleModel {
        [StreamId]
        public Guid ScheduleId { get; init; }

        public DateOnly Day { get; init; }
        public DateTime OccurredAt { get; init; }
      }

      public class SchedulePerspective : IPerspectiveFor<ScheduleModel, Scheduled> {
        public ScheduleModel Apply(ScheduleModel currentData, Scheduled eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ScheduleDbContext : DbContext {
        public ScheduleDbContext(DbContextOptions<ScheduleDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    // The schema SQL is embedded in a verbatim C# string, so a double quote in it reads doubled here,
    // and the schema is the one derived from the namespace.
    await Assert.That(output).Contains("DROP INDEX IF EXISTS \"\"testapp\"\".idx_schedule_day_json;", StringComparison.Ordinal)
      .Because("the index over the day count casts through integer, which a microsecond count overflows");
    await Assert.That(output).Contains("CREATE INDEX IF NOT EXISTS idx_schedule_day_bigint_json", StringComparison.Ordinal)
      .Because("a new expression needs a new name, or IF NOT EXISTS keeps the old index");
    await Assert.That(output).DoesNotContain("CREATE INDEX IF NOT EXISTS idx_schedule_day_json ", StringComparison.Ordinal);
    await Assert.That(output).Contains("CREATE INDEX IF NOT EXISTS idx_schedule_occurredat_json", StringComparison.Ordinal)
      .Because("an instant's cast did not change, so its index keeps its name and is not rebuilt");
    await Assert.That(output).DoesNotContain("DROP INDEX IF EXISTS \"\"testapp\"\".idx_schedule_occurredat_json", StringComparison.Ordinal);
  }

  /// <summary>
  /// A strong id is indexed over the expression its queries compare (#2560).
  /// </summary>
  /// <remarks>
  /// <para>
  /// A query reads a strong id in either stored form and compares it as a uuid:
  /// <c>uuid(CASE WHEN x LIKE '{%' THEN jsonb_extract_path_text(CAST(x AS jsonb), 'Value') ELSE x END)</c>, which
  /// PostgreSQL parses into the same tree as the cast the index is written with. The index has to be over that same
  /// expression, or the planner never uses it.
  /// </para>
  /// <para>
  /// Before this a strong id had no cast at all, so no index was built for one (a declaration on it was refused
  /// with WHIZ303). There is no earlier index to replace, so the index takes the name every other field's does. A
  /// nullable id is stored and read as the id itself, so it takes the same expression.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AStrongIdIsIndexedOverTheExpressionItsQueriesCompareAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      [WhizbangId]
      public readonly partial struct OrderId;

      public record Shipped : IEvent;

      public record ShipmentModel {
        [StreamId]
        public Guid ShipmentId { get; init; }

        [Indexed]
        public OrderId OrderId { get; init; }

        [Indexed]
        public OrderId? ParentId { get; init; }
      }

      public class ShipmentPerspective : IPerspectiveFor<ShipmentModel, Shipped> {
        public ShipmentModel Apply(ShipmentModel currentData, Shipped eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ShipmentDbContext : DbContext {
        public ShipmentDbContext(DbContextOptions<ShipmentDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    foreach (var key in new[] { "OrderId", "ParentId" }) {
      var name = key.ToLowerInvariant();
      await Assert.That(output).Contains($"CREATE INDEX IF NOT EXISTS idx_shipment_{name}_json ON ", StringComparison.Ordinal)
        .Because("a declared index on a strong id is built");
      await Assert.That(output).Contains(
          $"(((CASE WHEN (data ->> '{key}') LIKE '{{{{%' THEN jsonb_extract_path_text((data ->> '{key}')::jsonb, 'Value') "
          + $"ELSE (data ->> '{key}') END)::uuid))",
          StringComparison.Ordinal)
        .Because("the index has to be over the expression a query reads the id with, in either stored form; the "
          + "braces read doubled because the schema SQL runs as a format string");
      await Assert.That(output).DoesNotContain($"(data ->> '{key}'))", StringComparison.Ordinal)
        .Because("no index may be built over the plain text of a strong id, which no query compares");
    }
  }

  /// <summary>
  /// A model whose document has to be stored opaquely gets no index over that document, because no
  /// query against it would ever reach one.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A model holding an abstract member cannot be mapped property by property, so it is stored as a
  /// single serialized value. A filter on a field inside that value never compiles to the extraction
  /// an index would be built over, which makes the index pure cost: rebuilt on every write, scanned
  /// by nothing.
  /// </para>
  /// <para>
  /// Skipping it is only safe because WHIZ304 says so out loud at build time. Silence here would
  /// leave the author believing the field is indexed, which is the failure this whole family of
  /// checks exists to prevent.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AnOpaquelyStoredModelGetsNoIndexOverItsDocumentAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      public abstract class PaymentMethod {
        public string Name { get; init; } = string.Empty;
      }

      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        public PaymentMethod? Payment { get; init; }

        [Indexed]
        public int Count { get; init; }
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).DoesNotContain("'Count'", StringComparison.Ordinal)
      .Because("the document is stored as one serialized value, so an index over an extraction from "
        + "it would be maintained on every write and could never be scanned");
  }

  /// <summary>
  /// An ordinary record still gets its index, which is the case the skip must not swallow.
  /// </summary>
  /// <remarks>
  /// A record was classified as opaquely stored on every occasion until the detection was narrowed
  /// to public properties, because the compiler generates a protected <c>EqualityContract</c> of the
  /// abstract type <c>System.Type</c>. A skip added on top of that behavior would have silently
  /// dropped the index for nearly every model. This is the test that would have caught it.
  /// </remarks>
  [Test]
  public async Task AnOrdinaryRecordStillGetsItsIndexAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Rank')::integer)", StringComparison.Ordinal)
      .Because("a record of an int and a string is mapped property by property like any other "
        + "model, so its extraction is exactly what a query produces");
  }

  /// <summary>
  /// A field can opt out of a blanket declaration, which is the only way to say "all but this one".
  /// </summary>
  /// <remarks>
  /// <para>
  /// A per-field declaration overrides the model's, so asking for no kind at all means no index. That
  /// is what makes <c>[IndexAllFields]</c> usable on a real model: without it the blanket is
  /// all-or-nothing, and a model with one field nobody filters has to give up the blanket entirely
  /// or carry write amplification for a column that is never read.
  /// </para>
  /// <para>
  /// This was previously covered only by a test asserting the attribute returns the kind it was
  /// given, which proves the attribute stores a value and nothing about whether opting out works.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AFieldCanOptOutOfABlanketDeclarationAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      [IndexAllFields]
      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        public int Counted { get; init; }

        [Indexed(IndexKinds.None)]
        public int NeverFiltered { get; init; }
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Counted')::integer)", StringComparison.Ordinal)
      .Because("the blanket still covers everything it was not told to skip");
    await Assert.That(output).DoesNotContain("'NeverFiltered'", StringComparison.Ordinal)
      .Because("a per-field declaration overrides the model's, so asking for no kind is how a field "
        + "declines an index it would otherwise be given");
  }

  // ========================================
  // [Indexed] is universal
  // ========================================

  /// <summary>
  /// A promoted field asks for its index the same way a document field does.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The attribute names the author's intent, which is the same in both places: this field is
  /// filtered, make it fast. Where the index goes is the framework's knowledge, not theirs, and it
  /// follows from whether the field was promoted. <c>[PhysicalField]</c> says promote, and
  /// <c>[Indexed]</c> says index, so the two together say promote and index.
  /// </para>
  /// <para>
  /// Before this, an author had to know their model was stored as a document to pick the right
  /// attribute, and pick a different one for a promoted field. Two names for one intent, where the
  /// difference between them was a storage detail the framework already knows.
  /// </para>
  /// </remarks>
  [Test]
  public async Task APromotedFieldIsIndexedByTheSameAttributeAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        [PhysicalField]
        [Indexed]
        public Guid TenantId { get; init; }

        [PhysicalField]
        public string NotFiltered { get; init; } = string.Empty;
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("(\"\"tenant_id\"\")", StringComparison.Ordinal)
      .Because("the field was promoted to a column and asked to be indexed, so the index belongs on "
        + "the column rather than over an extraction from a document it is no longer in");
    // Only index statements: the schema also backfills a newly added column from the document, which
    // reads this key on purpose.
    var indexStatements = output.Split('\n').Where(l => l.Contains("CREATE INDEX", StringComparison.Ordinal));
    await Assert.That(indexStatements.Any(l => l.Contains("data ->> 'TenantId'", StringComparison.Ordinal))).IsFalse()
      .Because("a promoted field is indexed on its column; an expression index over the document would "
        + "duplicate it, and on a Split model would be built on a key that is never there");
  }

  /// <summary>A promoted field that asks for nothing gets no index of its own.</summary>
  [Test]
  public async Task APromotedFieldWithoutTheAttributeIsNotIndexedAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        [PhysicalField]
        public string NotFiltered { get; init; } = string.Empty;
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).DoesNotContain("(\"\"not_filtered\"\")", StringComparison.Ordinal)
      .Because("every index is write amplification, so a promoted column nobody filters pays for "
        + "nothing");
  }

  /// <summary>
  /// A field compared both with and without regard to case gets an index for each comparison.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The fold is part of the indexed expression, so the two are different indexes and neither answers
  /// the other's query. A field filtered both ways therefore needs both, and the attribute repeating
  /// is how that is asked for.
  /// </para>
  /// <para>
  /// Asserted through the generator rather than over hand-built declarations, because the failure this
  /// catches is in the discovery that builds them: one declaration per field collapses the pair, emits
  /// only the folded index, and leaves every case-sensitive query on the field scanning while the
  /// author can see an index on it.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AFieldComparedBothWaysGetsAnIndexForEachAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        [Indexed]
        [Indexed(caseInsensitive: true)]
        public string Label { get; init; } = string.Empty;
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("(lower(data ->> 'Label'))", StringComparison.Ordinal)
      .Because("a comparison that folds case is answered only by an index over the folded value");
    await Assert.That(output).Contains("_label_json ", StringComparison.Ordinal)
      .Because("the unfolded declaration still has to produce its own index, or every "
        + "case-sensitive query on the field scans");
    await Assert.That(output).Contains("_label_ci_json ", StringComparison.Ordinal)
      .Because("the folded index needs a name of its own, or the second CREATE INDEX IF NOT EXISTS "
        + "quietly does nothing");
  }

  /// <summary>
  /// Case folding asked for on a field that is not text is dropped, leaving the index it can carry.
  /// </summary>
  /// <remarks>
  /// Folding is a property of text, so there is nothing to fold on a number and no expression to
  /// build. Dropped rather than emitted, since <c>lower()</c> over a numeric extraction is a different
  /// value again, and reported instead by WHIZ305 so the author hears about it.
  /// </remarks>
  [Test]
  public async Task CaseFoldingIsDroppedForAFieldThatIsNotTextAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Reported : IEvent;

      public record ReportModel {
        [StreamId]
        public Guid ReportId { get; init; }

        [Indexed(caseInsensitive: true)]
        public int Count { get; init; }
      }

      public class ReportPerspective : IPerspectiveFor<ReportModel, Reported> {
        public ReportModel Apply(ReportModel currentData, Reported eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ReportDbContext : DbContext {
        public ReportDbContext(DbContextOptions<ReportDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("((data ->> 'Count')::integer)", StringComparison.Ordinal)
      .Because("the index the field can carry is still the one asked for, so it is still built");
    // Index statements only: the output also carries the framework's migrations, whose search fold
    // lowercases text on purpose.
    var indexStatements = output.Split('\n').Where(l => l.Contains("CREATE INDEX", StringComparison.Ordinal));
    await Assert.That(indexStatements.Any(l => l.Contains("lower(", StringComparison.Ordinal))).IsFalse()
      .Because("there is nothing to fold on a number, and folding the extraction before the cast "
        + "would index a different value than any query produces");
  }

  /// <summary>
  /// A model the mapped path cannot materialize is stored opaquely instead of failing at startup.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The end of the chain the discovery starts: a nested positional record whose constructor takes a
  /// collection cannot be constructed by Entity Framework, so the document takes the opaque form,
  /// where the serializer handles it and Entity Framework never looks inside.
  /// </para>
  /// <para>
  /// Asserted on the emitted configuration rather than on the discovery, because the discovery
  /// answering correctly and the generator acting on it are two different things, and the failure
  /// this prevents is a service that will not start.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AModelTheMappedPathCannotMaterializeIsStoredOpaquelyAsync() {
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync("""
      using System;
      using System.Collections.Generic;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Spoke : IEvent;

      public record AttachedFileRef(Guid UploadId, string FileName);

      public record TurnMessage(
        Guid MessageId, string Content, IReadOnlyList<AttachedFileRef>? AttachedFiles = null);

      public class ConversationModel {
        [StreamId]
        public Guid ConversationId { get; init; }

        public List<TurnMessage> Messages { get; init; } = [];
      }

      public class ConversationPerspective : IPerspectiveFor<ConversationModel, Spoke> {
        public ConversationModel Apply(ConversationModel currentData, Spoke eventData) => currentData;
      }

      [WhizbangDbContext]
      public class ConversationDbContext : DbContext {
        public ConversationDbContext(DbContextOptions<ConversationDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("HasColumnType(\"jsonb\")", StringComparison.Ordinal)
      .Because("the opaque form stores the document as one value the serializer owns, which is the "
        + "only form that can round-trip this shape");
    await Assert.That(output).DoesNotContain("ComplexProperty(e => e.Data", StringComparison.Ordinal)
      .Because("the mapped form is what fails model validation for this shape, so it must not be "
        + "the one emitted");
  }

  /// <summary>
  /// A protected model member that asks for a hashed lookup is indexed over the hash it stores, the expression a lookup on
  /// it is translated to; one declared plaintext, or not indexed, gets no hash index (#2918).
  /// </summary>
  [Test]
  public async Task AHashedLookupMember_IsIndexedOverItsStoredHash_AndOnlyItAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync("""
      using System;
      using System.Text.Json.Serialization;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record Opened : IEvent;

      public record BaseMember {
        [Protected(DataClass.PersonalData, Indexed = true)] public string? Phone { get; init; }
      }

      public record MemberModel(
          [property: StreamId, DataSubjectId] Guid MemberId,
          [property: Protected(DataClass.PersonalData, Indexed = true), JsonPropertyName("mail")] string? Email,
          [property: Protected(DataClass.PersonalData, Indexed = true, Storage = ProtectedStorage.Plaintext)] string? Handle,
          [property: Protected(DataClass.PersonalData)] string? Name,
          [Protected(DataClass.PersonalData, Indexed = true)] string? Alias) : BaseMember;

      public class MemberPerspective : IPerspectiveFor<MemberModel, Opened> {
        public MemberModel Apply(MemberModel currentData, Opened eventData) => currentData;
      }

      [WhizbangDbContext]
      public class MemberDbContext : DbContext {
        public MemberDbContext(DbContextOptions<MemberDbContext> options) : base(options) { }
      }
      """);

    var output = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(output).Contains("CREATE INDEX IF NOT EXISTS idx_member_mail_h ON", StringComparison.Ordinal);
    await Assert.That(output).Contains("((jsonb_extract_path_text(data, 'mail', 'h')))", StringComparison.Ordinal);
    await Assert.That(output).Contains("((jsonb_extract_path_text(data, 'Phone', 'h')))", StringComparison.Ordinal)
      .Because("an indexed member a base model declares is indexed too");
    await Assert.That(output).Contains("((jsonb_extract_path_text(data, 'Alias', 'h')))", StringComparison.Ordinal)
      .Because("an attribute on a positional record's parameter counts");
    await Assert.That(output).DoesNotContain("'Handle', 'h'", StringComparison.Ordinal).Because("a plaintext member stores no hash");
    await Assert.That(output).DoesNotContain("'Name', 'h'", StringComparison.Ordinal).Because("a member not indexed stores no hash");
  }
}
