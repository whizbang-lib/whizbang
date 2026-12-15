// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Whizbang.Data.EFCore.Postgres.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Coverage tests for <see cref="EFCorePerspectiveConfigurationGenerator"/> targeting
/// branches not exercised by the diagnostics test suite: library-assembly skip,
/// MSBuild identifier-length overrides, DbContext schema fallbacks, storage-mode and
/// physical/vector/discriminator field extraction, column-type mapping, and the
/// recursive polymorphic-model detection paths.
/// </summary>
/// <tests>src/Whizbang.Data.EFCore.Postgres.Generators/EFCorePerspectiveConfigurationGenerator.cs</tests>
[Category("SourceGenerators")]
public class EFCorePerspectiveConfigurationGeneratorCoverageTests {
  private const string GENERATED_FILE = "WhizbangModelBuilderExtensions.g.cs";

  /// <summary>
  /// Standard-mode snippet marker (ComplexProperty().ToJson() path).
  /// </summary>
  /// <remarks>
  /// The call itself rather than the whole statement, because the builder is configured in a block
  /// once a model has temporal properties to convert. What identifies the path is that the document
  /// is mapped as a complex property at all, not how many lines configure it.
  /// </remarks>
  private const string STANDARD_CONFIG_MARKER = "d.ToJson(\"data\");";

  /// <summary>Polymorphic-mode snippet marker (Property().HasColumnType("jsonb") path).</summary>
  private const string POLYMORPHIC_CONFIG_MARKER = "POLYMORPHIC MODEL";

  #region Library assembly skip

  /// <summary>
  /// Test that the generator produces NOTHING when run inside the library assembly itself
  /// (Whizbang.Data.EFCore.Postgres) - only consuming projects get the extension class.
  /// The same source in a consumer-named assembly generates the file, proving the assembly
  /// name is the discriminating factor.
  /// </summary>
  [Test]
  public async Task Generator_InLibraryAssemblyItself_SkipsGenerationAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public record ProductDto(string Name);

        public class ProductPerspective(IPerspectiveStore<ProductDto> store)
          : IPerspectiveFor<ProductDto, ProductCreated> {
          public ProductDto Apply(ProductDto currentData, ProductCreated @event) => currentData;
        }

        public record ProductCreated : IEvent;
        """;

    // Act
    var libraryResult = _runGeneratorWithAssemblyName(source, "Whizbang.Data.EFCore.Postgres");
    var consumerResult = _runGeneratorWithAssemblyName(source, "ConsumerApp");

    // Assert - library assembly: no sources, no diagnostics (early return before any reporting)
    await Assert.That(libraryResult.GeneratedTrees).IsEmpty();
    await Assert.That(libraryResult.Diagnostics).IsEmpty();

    // Consumer assembly: the extension file IS generated from identical source
    var consumerFileNames = consumerResult.GeneratedTrees
        .Select(t => Path.GetFileName(t.FilePath))
        .ToList();
    await Assert.That(consumerFileNames).Contains(GENERATED_FILE);
  }

  #endregion

  #region Max identifier length override (MSBuild property)

  /// <summary>
  /// Test that WhizbangMaxIdentifierLength lowers the limit: a table name valid under
  /// PostgreSQL's default 63 bytes fails a 20-byte override, and the diagnostic names
  /// the overridden provider limits.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithSmallMaxIdentifierOverride_ReportsWHIZ820AgainstOverrideAsync() {
    // Arrange - "ProductDetails" => wh_per_product_details (22 bytes) > 20-byte override
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public record ProductDetails(string Name);

        public class ProductDetailsPerspective(IPerspectiveStore<ProductDetails> store)
          : IPerspectiveFor<ProductDetails, ProductCreated> {
          public ProductDetails Apply(ProductDetails currentData, ProductCreated @event) => currentData;
        }

        public record ProductCreated : IEvent;
        """;
    var globalOptions = new Dictionary<string, string> {
      ["build_property.WhizbangMaxIdentifierLength"] = "20"
    };

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source, globalOptions);

    // Assert - WHIZ820 emitted against the overridden limit
    var whiz820 = result.Diagnostics.FirstOrDefault(d => d.Id == "WHIZ820");
    await Assert.That(whiz820).IsNotNull();
    await Assert.That(whiz820!.GetMessage(CultureInfo.InvariantCulture)).Contains("override: 20");
    await Assert.That(whiz820.GetMessage(CultureInfo.InvariantCulture)).Contains("20 bytes");

    // Failing perspective is excluded from the generated configuration
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).DoesNotContain("wh_per_product_details");
  }

  /// <summary>
  /// Test that WhizbangMaxIdentifierLength raises the limit: a table name over
  /// PostgreSQL's default 63 bytes passes a 128-byte override and is generated.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithLargeMaxIdentifierOverride_AllowsLongTableNameAsync() {
    // Arrange - same model name that fails the default 63-byte limit in the diagnostics suite
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public record VeryLongModelNameThatWillDefinitelyExceedTheSixtyThreeByteLimitForPostgres(string Name);

        public class TestPerspective(IPerspectiveStore<VeryLongModelNameThatWillDefinitelyExceedTheSixtyThreeByteLimitForPostgres> store)
          : IPerspectiveFor<VeryLongModelNameThatWillDefinitelyExceedTheSixtyThreeByteLimitForPostgres, ProductCreated> {
          public VeryLongModelNameThatWillDefinitelyExceedTheSixtyThreeByteLimitForPostgres Apply(VeryLongModelNameThatWillDefinitelyExceedTheSixtyThreeByteLimitForPostgres currentData, ProductCreated @event) => currentData;
        }

        public record ProductCreated : IEvent;
        """;
    var globalOptions = new Dictionary<string, string> {
      ["build_property.WhizbangMaxIdentifierLength"] = "128"
    };

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source, globalOptions);

    // Assert - no WHIZ820 and the long table name is generated
    var whiz820 = result.Diagnostics.FirstOrDefault(d => d.Id == "WHIZ820");
    await Assert.That(whiz820).IsNull();

    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("wh_per_very_long_model_name");
  }

  #endregion

  #region Declared but unset table-naming property (#1660)

  /// <summary>
  /// The package declares WhizbangStripTableNameSuffixes compiler-visible, so a project that never sets it
  /// still hands the generator an empty value. The table keeps its stripped name, the one it had before the
  /// property became visible, instead of gaining the model's suffix.
  /// </summary>
  [Test]
  [Arguments("")]
  [Arguments("   ")]
  public async Task Generator_WithBlankStripSuffixesProperty_KeepsStrippedTableNameAsync(string raw) {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public record ActiveTenantModel(string Name);

        public class ActiveTenantPerspective(IPerspectiveStore<ActiveTenantModel> store)
          : IPerspectiveFor<ActiveTenantModel, TenantActivated> {
          public ActiveTenantModel Apply(ActiveTenantModel currentData, TenantActivated @event) => currentData;
        }

        public record TenantActivated : IEvent;
        """;
    var globalOptions = new Dictionary<string, string> {
      ["build_property.WhizbangStripTableNameSuffixes"] = raw
    };

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source, globalOptions);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("entity.ToTable(\"wh_per_active_tenant__store\", t => t.ExcludeFromMigrations());");
    await Assert.That(generated).DoesNotContain("wh_per_active_tenant_model");
  }

  #endregion

  #region DbContext schema discovery fallbacks

  /// <summary>
  /// Test that attributed classes with non-DbContext base chains and DbContext subclasses
  /// WITHOUT [WhizbangDbContext] are both ignored for schema discovery - the generated
  /// code falls back to the "public" schema.
  /// </summary>
  [Test]
  public async Task Generator_NonWhizbangDbContextClasses_FallBackToPublicSchemaAsync() {
    // Arrange
    const string source = """
        using System;
        using Microsoft.EntityFrameworkCore;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class BaseThing {
        }

        [Obsolete("attributed with a base chain, but not a DbContext")]
        public class DerivedThing : BaseThing {
        }

        [Obsolete("a DbContext without [WhizbangDbContext] must not be discovered")]
        public class PlainContext : DbContext {
        }

        public record ProductDto(string Name);

        public class ProductPerspective(IPerspectiveStore<ProductDto> store)
          : IPerspectiveFor<ProductDto, ProductCreated> {
          public ProductDto Apply(ProductDto currentData, ProductCreated @event) => currentData;
        }

        public record ProductCreated : IEvent;
        """;

    // Act
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync(source);

    // Assert - no schema discovered => default "public"
    var generated = result.GeneratedSources
        .First(s => s.HintName == GENERATED_FILE)
        .SourceText.ToString();
    await Assert.That(generated).Contains("modelBuilder.HasDefaultSchema(\"public\")");
  }

  /// <summary>
  /// Test that a namespace ending in a generic segment ("API") derives the schema from
  /// the second-to-last segment with the "Service" suffix stripped:
  /// "TestApp.OrderService.API" => "order".
  /// </summary>
  [Test]
  public async Task Generator_DbContextInApiNamespace_DerivesSchemaFromParentSegmentAsync() {
    // Arrange
    const string source = """
        using Microsoft.EntityFrameworkCore;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;
        using Whizbang.Data.EFCore.Custom;

        namespace TestApp.OrderService.API;

        public record OrderItem(string Sku);

        public class OrderPerspective(IPerspectiveStore<OrderItem> store)
          : IPerspectiveFor<OrderItem, ItemCreated> {
          public OrderItem Apply(OrderItem currentData, ItemCreated @event) => currentData;
        }

        public record ItemCreated : IEvent;

        [WhizbangDbContext]
        public class OrderDbContext : DbContext {
          public OrderDbContext(DbContextOptions<OrderDbContext> options) : base(options) { }
        }
        """;

    // Act
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync(source);

    // Assert - "TestApp.OrderService.API" => segment "OrderService" => "order"
    var generated = result.GeneratedSources
        .First(s => s.HintName == GENERATED_FILE)
        .SourceText.ToString();
    await Assert.That(generated).Contains("modelBuilder.HasDefaultSchema(\"order\")");
  }

  /// <summary>
  /// A <c>[WhizbangDbContext]</c> with no <c>Schema</c> set, declared in the global namespace, has no
  /// namespace segment to derive a schema name from, so the derivation must land on Postgres's own
  /// default schema.
  /// </summary>
  /// <remarks>
  /// This is issue #707 seen from the perspective-configuration side. Roslyn renders the global
  /// namespace as the literal text <c>&lt;global namespace&gt;</c>, so a derivation that inspected the
  /// display string instead of asking the symbol produced
  /// <c>HasDefaultSchema("&lt;global namespace&gt;")</c> — a schema name that cannot exist, failing
  /// every query the context issues. The sibling test in
  /// <c>EFCoreGeneratorsGlobalNamespaceSchemaTests</c> runs the same source WITHOUT EF Core
  /// references, so <c>: DbContext</c> does not bind there and schema discovery exits before the
  /// derivation ever runs; the references are what make this one reach it.
  /// </remarks>
  [Test]
  public async Task Generator_DbContextInTheGlobalNamespace_DerivesThePostgresDefaultSchemaAsync() {
    // Arrange - no namespace declaration at all
    const string source = """
        using Microsoft.EntityFrameworkCore;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;
        using Whizbang.Data.EFCore.Custom;

        public record RootItem(string Sku);

        public class RootPerspective(IPerspectiveStore<RootItem> store)
          : IPerspectiveFor<RootItem, RootCreated> {
          public RootItem Apply(RootItem currentData, RootCreated @event) => currentData;
        }

        public record RootCreated : IEvent;

        [WhizbangDbContext]
        public class RootDbContext : DbContext {
          public RootDbContext(DbContextOptions<RootDbContext> options) : base(options) { }
        }
        """;

    // Act
    var result = await GeneratorTestHelpers.RunEFCoreGeneratorWithEFCoreReferencesAsync(source);

    // Assert
    var generated = result.GeneratedSources
        .First(s => s.HintName == GENERATED_FILE)
        .SourceText.ToString();
    await Assert.That(generated).DoesNotContain("<global namespace>")
      .Because("Roslyn's placeholder for the global namespace is display text, never a schema name");
    await Assert.That(generated).Contains("modelBuilder.HasDefaultSchema(\"public\")")
      .Because("with no namespace segment to derive from, the derivation must produce Postgres's own default schema");
  }

  #endregion

  #region Storage mode and model-shape edge cases

  /// <summary>
  /// Test that a generic (open) perspective whose TModel is a type parameter is handled
  /// safely: no physical fields, no polymorphic detection, no split mode - and generation
  /// still succeeds for the discovered perspective.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_GenericPerspective_HandlesTypeParameterModelAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class GenericPerspective<TModel>(IPerspectiveStore<TModel> store)
          : IPerspectiveFor<TModel, ItemChanged> where TModel : class {
          public TModel Apply(TModel currentData, ItemChanged @event) => currentData;
        }

        public record ItemChanged : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert - discovered as one perspective; type-parameter model takes the null-safe paths
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("1 perspective(s)");
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that a model with [PerspectiveStorage(FieldStorageMode.Split)] is extracted
  /// (Split detection path) and still generates the standard configuration with its
  /// physical field columns. Split mode currently only feeds PerspectiveInfo metadata;
  /// snippet selection is driven by polymorphism.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_SplitStorageModel_GeneratesStandardConfigWithPhysicalFieldsAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        [PerspectiveStorage(FieldStorageMode.Split)]
        public class SensorReading {
          [PhysicalField]
          [Indexed]
          public string DeviceId { get; init; } = "";

          public string Payload { get; init; } = "";
        }

        public class SensorPerspective(IPerspectiveStore<SensorReading> store)
          : IPerspectiveFor<SensorReading, ReadingRecorded> {
          public SensorReading Apply(SensorReading currentData, ReadingRecorded @event) => currentData;
        }

        public record ReadingRecorded : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER);
    await Assert.That(generated).Contains("entity.Property<string>(\"device_id\")");
    await Assert.That(generated).Contains(".HasDatabaseName(\"ix_wh_per_sensor_reading_device_id\")");
  }

  /// <summary>
  /// A declared column type reaches the Entity Framework model configuration verbatim.
  /// </summary>
  /// <remarks>
  /// The model side and the DDL side derive the column type separately, so both have to honour the
  /// declaration or the model and the table describe different columns. This is the model side; the
  /// DDL side is covered in the service-registration generator's own tests.
  /// </remarks>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_DeclaredColumnType_ReachesTheModelConfigurationAsync() {
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Lineage {
          [PhysicalField(ColumnType = "uuid[]")]
          public Guid[] AncestorIds { get; init; } = [];
        }

        public class LineagePerspective(IPerspectiveStore<Lineage> store)
          : IPerspectiveFor<Lineage, LineageChanged> {
          public Lineage Apply(Lineage currentData, LineageChanged @event) => currentData;
        }

        public record LineageChanged : IEvent;
        """;

    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(".HasColumnType(\"uuid[]\")", StringComparison.Ordinal)
      .Because("a native array is the case the conventional mapping cannot reach, and the "
             + "derivation's fallback is text, so a declaration that did not win here would store "
             + "the array as a delimited string.");
  }

  /// <summary>
  /// Without a declaration the conventional mapping still decides.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithoutADeclaredColumnType_KeepsTheDerivedOneAsync() {
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Holder {
          [PhysicalField]
          public Guid OwnerId { get; init; }
        }

        public class HolderPerspective(IPerspectiveStore<Holder> store)
          : IPerspectiveFor<Holder, HolderChanged> {
          public Holder Apply(Holder currentData, HolderChanged @event) => currentData;
        }

        public record HolderChanged : IEvent;
        """;

    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(".HasColumnType(\"uuid\")", StringComparison.Ordinal)
      .Because("the declaration is opt-in, so the default behaviour has to be unchanged.");
  }

  /// <summary>
  /// Test that [PerspectiveStorage] with a non-Split mode (Extracted) takes the
  /// mode-mismatch branch and generates the standard configuration.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ExtractedStorageModel_GeneratesStandardConfigAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        [PerspectiveStorage(FieldStorageMode.Extracted)]
        public class SensorReading {
          [PhysicalField]
          public string DeviceId { get; init; } = "";
        }

        public class SensorPerspective(IPerspectiveStore<SensorReading> store)
          : IPerspectiveFor<SensorReading, ReadingRecorded> {
          public SensorReading Apply(SensorReading currentData, ReadingRecorded @event) => currentData;
        }

        public record ReadingRecorded : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER);
    await Assert.That(generated).Contains("entity.Property<string>(\"device_id\")");
  }

  #endregion

  #region Physical field extraction

  /// <summary>
  /// Test that [PhysicalField(MaxLength, ColumnName)] produces a text column under the custom
  /// column name. The length is a constraint on the table rather than the column's type, so the
  /// model says what the table says.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PhysicalFieldWithMaxLengthAndColumnName_GeneratesVarcharColumnAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Catalog {
          [PhysicalField(MaxLength = 100, ColumnName = "custom_sku")]
          public string Sku { get; init; } = "";
        }

        public class CatalogPerspective(IPerspectiveStore<Catalog> store)
          : IPerspectiveFor<Catalog, CatalogChanged> {
          public Catalog Apply(Catalog currentData, CatalogChanged @event) => currentData;
        }

        public record CatalogChanged : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("entity.Property<string>(\"custom_sku\")");
    await Assert.That(generated).Contains(".HasColumnName(\"custom_sku\")");
    await Assert.That(generated).Contains(".HasColumnType(\"text\")");
  }

  /// <summary>
  /// Test that MaxLength = 0 means "not set": the string column falls back to
  /// unlimited text with the default snake_case column name.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PhysicalFieldWithZeroMaxLength_GeneratesTextColumnAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Catalog {
          [PhysicalField(MaxLength = 0)]
          public string LongNotes { get; init; } = "";
        }

        public class CatalogPerspective(IPerspectiveStore<Catalog> store)
          : IPerspectiveFor<Catalog, CatalogChanged> {
          public Catalog Apply(Catalog currentData, CatalogChanged @event) => currentData;
        }

        public record CatalogChanged : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("entity.Property<string>(\"long_notes\")");
    await Assert.That(generated).Contains(".HasColumnType(\"text\")");
    await Assert.That(generated).DoesNotContain("varchar(");
  }

  /// <summary>
  /// Test that an indexed unique physical field generates a unique index.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_UniqueIndexedPhysicalField_GeneratesUniqueIndexAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Catalog {
          [PhysicalField(Unique = true)]
          [Indexed]
          public string Sku { get; init; } = "";
        }

        public class CatalogPerspective(IPerspectiveStore<Catalog> store)
          : IPerspectiveFor<Catalog, CatalogChanged> {
          public Catalog Apply(Catalog currentData, CatalogChanged @event) => currentData;
        }

        public record CatalogChanged : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("entity.HasIndex(\"sku\")");
    await Assert.That(generated).Contains(".HasDatabaseName(\"ix_wh_per_catalog_sku\")");
    await Assert.That(generated).Contains(".IsUnique()");
    await Assert.That(generated).Contains(".HasFilter(\"deleted_id = '00000000-0000-0000-0000-000000000000'\");")
      .Because("#3063: a value is unique among a model's live records; a deleted record keeps it without holding it");
  }

  /// <summary>
  /// #3063: a keyed model keeps no lives, so a unique field of its rows is unique across the table, with no filter.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_UniquePhysicalField_OfAKeyedModel_HasNoLiveFilterAsync() {
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public sealed record Cell {
          [StreamId] public Guid OwnerId { get; init; }
          [RowKey(Order = 1)] public Guid LevelId { get; init; }
          [PhysicalField(Unique = true)]
          [Indexed]
          public string Code { get; init; } = "";
        }

        public sealed record CellWritten(Guid LevelId, string Code) : IEvent;

        public sealed class Cells : IRouteOne<Cell, CellWritten> {
          public static Guid RowKey(CellWritten e) => e.LevelId;
          public Cell Apply(Cell current, CellWritten e) => current with { Code = e.Code };
        }
        """;

    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(".IsUnique();");
    await Assert.That(generated).DoesNotContain("HasFilter");
  }

  /// <summary>
  /// Test the full C#-to-PostgreSQL column type mapping for physical fields:
  /// numeric types, bool, Guid (incl. nullable), date/time types, and the text fallback.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PhysicalFieldTypes_MapToPostgresColumnTypesAsync() {
    // Arrange
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Telemetry {
          [PhysicalField]
          public int Quantity { get; init; }

          [PhysicalField]
          public long BigCount { get; init; }

          [PhysicalField]
          public short SmallCount { get; init; }

          [PhysicalField]
          public decimal Price { get; init; }

          [PhysicalField]
          public double Ratio { get; init; }

          [PhysicalField]
          public float Score { get; init; }

          [PhysicalField]
          public bool Active { get; init; }

          [PhysicalField]
          public Guid ExternalId { get; init; }

          [PhysicalField]
          public Guid? OptionalRef { get; init; }

          [PhysicalField]
          public DateTime LocalStamp { get; init; }

          [PhysicalField]
          public DateTimeOffset RecordedAt { get; init; }

          [PhysicalField]
          public DateOnly Day { get; init; }

          [PhysicalField]
          public TimeOnly TimeOfDay { get; init; }

          [PhysicalField]
          public char Code { get; init; }
        }

        public class TelemetryPerspective(IPerspectiveStore<Telemetry> store)
          : IPerspectiveFor<Telemetry, TelemetryRecorded> {
          public Telemetry Apply(Telemetry currentData, TelemetryRecorded @event) => currentData;
        }

        public record TelemetryRecorded : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert - one shadow property per field, with the mapped PostgreSQL column type
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();

    await Assert.That(generated).Contains("entity.Property<int>(\"quantity\")");
    await Assert.That(generated).Contains(".HasColumnType(\"integer\")");
    await Assert.That(generated).Contains("entity.Property<long>(\"big_count\")");
    await Assert.That(generated).Contains(".HasColumnType(\"bigint\")");
    await Assert.That(generated).Contains("entity.Property<short>(\"small_count\")");
    await Assert.That(generated).Contains(".HasColumnType(\"smallint\")");
    await Assert.That(generated).Contains("entity.Property<decimal>(\"price\")");
    await Assert.That(generated).Contains(".HasColumnType(\"decimal\")");
    await Assert.That(generated).Contains("entity.Property<double>(\"ratio\")");
    await Assert.That(generated).Contains(".HasColumnType(\"double precision\")");
    await Assert.That(generated).Contains("entity.Property<float>(\"score\")");
    await Assert.That(generated).Contains(".HasColumnType(\"real\")");
    await Assert.That(generated).Contains("entity.Property<bool>(\"active\")");
    await Assert.That(generated).Contains(".HasColumnType(\"boolean\")");
    await Assert.That(generated).Contains("entity.Property<global::System.Guid>(\"external_id\")");
    await Assert.That(generated).Contains(".HasColumnType(\"uuid\")");

    // Nullability preserved on the shadow property; column type still uuid
    await Assert.That(generated).Contains("entity.Property<global::System.Guid?>(\"optional_ref\")");

    await Assert.That(generated).Contains("entity.Property<global::System.DateTime>(\"local_stamp\")");
    await Assert.That(generated).DoesNotContain(".HasColumnType(\"timestamp\")")
      .Because("a DateTime column is timestamptz in the table, and the model describes the same column.");
    await Assert.That(generated).Contains("entity.Property<global::System.DateTimeOffset>(\"recorded_at\")");
    await Assert.That(generated).Contains(".HasColumnType(\"timestamptz\")");
    await Assert.That(generated).Contains("entity.Property<global::System.DateOnly>(\"day\")");
    await Assert.That(generated).Contains(".HasColumnType(\"date\")");
    await Assert.That(generated).Contains("entity.Property<global::System.TimeOnly>(\"time_of_day\")");
    await Assert.That(generated).Contains(".HasColumnType(\"time\")");

    // char has no dedicated mapping - falls back to text
    await Assert.That(generated).Contains("entity.Property<char>(\"code\")");
    await Assert.That(generated).Contains(".HasColumnType(\"text\")");
  }

  #endregion

  #region Vector field extraction

  /// <summary>
  /// Test [VectorField] with every named argument: HNSW index type, L2 metric,
  /// custom column name, and IndexLists - including the pgvector extension requirement.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_VectorFieldWithHnswAndL2_GeneratesHnswIndexWithL2OperatorsAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Document {
          [VectorField(768, DistanceMetric = VectorDistanceMetric.L2, IndexType = VectorIndexType.HNSW, ColumnName = "embedding_vec", IndexLists = 200)]
          [Indexed]
          public float[]? Embedding { get; init; }
        }

        public class DocumentPerspective(IPerspectiveStore<Document> store)
          : IPerspectiveFor<Document, DocumentIndexed> {
          public Document Apply(Document currentData, DocumentIndexed @event) => currentData;
        }

        public record DocumentIndexed : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();

    await Assert.That(generated).Contains("entity.Property<global::Pgvector.Vector?>(\"embedding_vec\")");
    await Assert.That(generated).Contains(".HasColumnType(\"vector(768)\")");
    await Assert.That(generated).Contains(".HasDatabaseName(\"ix_wh_per_document_embedding_vec_vec\")");
    await Assert.That(generated).Contains(".HasMethod(\"hnsw\")");
    await Assert.That(generated).Contains(".HasOperators(\"vector_l2_ops\")");
    await Assert.That(generated).Contains("modelBuilder.HasPostgresExtension(\"vector\")");
  }

  /// <summary>
  /// Test [VectorField] with InnerProduct metric and default index type (IVFFlat).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_VectorFieldWithInnerProduct_GeneratesIvfflatWithInnerProductOperatorsAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Article {
          [VectorField(384, DistanceMetric = VectorDistanceMetric.InnerProduct)]
          [Indexed]
          public float[]? Embedding { get; init; }
        }

        public class ArticlePerspective(IPerspectiveStore<Article> store)
          : IPerspectiveFor<Article, ArticleIndexed> {
          public Article Apply(Article currentData, ArticleIndexed @event) => currentData;
        }

        public record ArticleIndexed : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();

    await Assert.That(generated).Contains("entity.Property<global::Pgvector.Vector?>(\"embedding\")");
    await Assert.That(generated).Contains(".HasColumnType(\"vector(384)\")");
    await Assert.That(generated).Contains(".HasMethod(\"ivfflat\")");
    await Assert.That(generated).Contains(".HasOperators(\"vector_ip_ops\")");
  }

  /// <summary>
  /// Test that [VectorField()] generates the vector column but NO index,
  /// while still requiring the pgvector extension.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_VectorFieldNotIndexed_OmitsVectorIndexAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Snapshot {
          [VectorField(128)]
          public float[]? Embedding { get; init; }
        }

        public class SnapshotPerspective(IPerspectiveStore<Snapshot> store)
          : IPerspectiveFor<Snapshot, SnapshotTaken> {
          public Snapshot Apply(Snapshot currentData, SnapshotTaken @event) => currentData;
        }

        public record SnapshotTaken : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();

    await Assert.That(generated).Contains(".HasColumnType(\"vector(128)\")");
    await Assert.That(generated).DoesNotContain(".HasMethod(");
    await Assert.That(generated).DoesNotContain(".HasOperators(");
    await Assert.That(generated).Contains("modelBuilder.HasPostgresExtension(\"vector\")");
  }

  /// <summary>
  /// Test that an out-of-range distance metric value falls back to cosine operators.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_VectorFieldWithUnknownDistanceMetric_FallsBackToCosineOperatorsAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Sketch {
          [VectorField(64, DistanceMetric = (VectorDistanceMetric)99)]
          [Indexed]
          public float[]? Embedding { get; init; }
        }

        public class SketchPerspective(IPerspectiveStore<Sketch> store)
          : IPerspectiveFor<Sketch, SketchSaved> {
          public Sketch Apply(Sketch currentData, SketchSaved @event) => currentData;
        }

        public record SketchSaved : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(".HasColumnType(\"vector(64)\")");
    await Assert.That(generated).Contains(".HasOperators(\"vector_cosine_ops\")");
  }

  #endregion

  #region Polymorphic document index follows [PerspectiveQueries]

  /// <summary>A polymorphic model whose queries declare a given document-matching stance.</summary>
  private static string _polymorphicSource(string modelAttribute) => $$"""
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public abstract class Fee {
        public string Code { get; init; } = "";
      }

      {{modelAttribute}}
      public record InvoiceDto {
        public string Number { get; init; } = "";
        public Fee? Fee { get; init; }
      }

      public class InvoicePerspective(IPerspectiveStore<InvoiceDto> store)
        : IPerspectiveFor<InvoiceDto, InvoiceRaised> {
        public InvoiceDto Apply(InvoiceDto currentData, InvoiceRaised @event) => currentData;
      }

      public record InvoiceRaised : IEvent;
      """;

  private const string POLYMORPHIC_DATA_GIN = "entity.HasIndex(e => e.Data).HasMethod(\"gin\");";

  /// <summary>
  /// The polymorphic model's whole-document index answers the same lookups the schema's does, so it
  /// follows the same declaration: built only for <c>MatchOnAnyField = true</c>.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("")]
  [Arguments("[PerspectiveQueries(MatchOnAnyField = false)]")]
  [Arguments("[PerspectiveQueries(MatchOnMetadata = true)]")]
  public async Task Generator_PolymorphicModelWithoutTheOptIn_DeclaresNoDocumentIndexAsync(string modelAttribute) {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(_polymorphicSource(modelAttribute));
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);

    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_DATA_GIN)
      .Because("the model did not declare that its queries match on any field");
    await Assert.That(generated).Contains("entity.HasIndex(e => e.Scope).HasMethod(\"gin\");")
      .Because("the scope index serves scope matching, which this declaration is not about");
  }

  /// <summary>Declaring that queries match on any field keeps the polymorphic document index.</summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PolymorphicModelThatMatchesOnAnyField_DeclaresTheDocumentIndexAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(
      _polymorphicSource("[PerspectiveQueries(MatchOnAnyField = true)]"));
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);

    await Assert.That(generated).Contains(POLYMORPHIC_DATA_GIN);
  }

  #endregion

  #region Polymorphic discriminator extraction

  /// <summary>
  /// Test that [PolymorphicDiscriminator] produces an indexed, non-unique text column
  /// (default snake_case name) and that the polymorphic entity configuration is selected
  /// for the model containing the abstract property.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PolymorphicDiscriminator_GeneratesIndexedTextColumnAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public record OrderDto {
          public string Number { get; init; } = "";
          public PaymentMethod? Payment { get; init; }

          [PolymorphicDiscriminator]
          public string PaymentKind { get; init; } = "";
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert - polymorphic snippet + discriminator shadow column with index
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();

    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
    await Assert.That(generated).Contains("entity.Property<global::System.String>(\"payment_kind\")");
    await Assert.That(generated).Contains(".HasColumnType(\"text\")");
    await Assert.That(generated).Contains(".HasDatabaseName(\"ix_wh_per_order_payment_kind\")");

    // Discriminators are never unique
    await Assert.That(generated).DoesNotContain(".IsUnique();");
  }

  /// <summary>
  /// Test that [PolymorphicDiscriminator(ColumnName = ...)] overrides the column name.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PolymorphicDiscriminatorWithColumnName_UsesCustomColumnNameAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public record InvoiceDto {
          public PaymentMethod? Payment { get; init; }

          [PolymorphicDiscriminator(ColumnName = "ptype")]
          public string PaymentKind { get; init; } = "";
        }

        public class InvoicePerspective(IPerspectiveStore<InvoiceDto> store)
          : IPerspectiveFor<InvoiceDto, InvoiceIssued> {
          public InvoiceDto Apply(InvoiceDto currentData, InvoiceIssued @event) => currentData;
        }

        public record InvoiceIssued : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("entity.Property<global::System.String>(\"ptype\")");
    await Assert.That(generated).Contains(".HasDatabaseName(\"ix_wh_per_invoice_ptype\")");
    await Assert.That(generated).DoesNotContain("payment_kind");
  }

  #endregion

  #region Polymorphic model detection

  /// <summary>
  /// Test that an abstract property nested inside a concrete wrapper type is detected
  /// recursively and switches the model to the polymorphic configuration.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithNestedAbstractProperty_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public record OrderDto {
          public OrderDetails? Details { get; init; }
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
    await Assert.That(generated).Contains("entity.Property(e => e.Data).HasColumnName(\"data\").HasColumnType(\"jsonb\")");
  }

  /// <summary>
  /// Test that a List of a concrete wrapper containing an abstract property is detected
  /// through the collection element type.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithListOfWrapperType_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public record OrderDto {
          public List<OrderDetails> History { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that IReadOnlyList of an abstract element type is detected (collection
  /// interface variant of the element-type extraction).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithReadOnlyListOfAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public record OrderDto {
          public IReadOnlyList<PaymentMethod> Methods { get; init; } = new List<PaymentMethod>();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that Dictionary is NOT a recognized collection (element extraction returns null),
  /// but its abstract type ARGUMENT is still detected via the generic-argument scan.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithDictionaryOfAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public record OrderDto {
          public Dictionary<string, PaymentMethod> ByName { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that a generic type argument which is itself a concrete wrapper containing an
  /// abstract property is detected recursively through the argument scan.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithDictionaryOfWrapperType_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public record OrderDto {
          public Dictionary<string, OrderDetails> ByRegion { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that a self-referencing model terminates via cycle detection and is stored as one
  /// opaque document, because the mapped path keeps only the first level of a recursive type
  /// (#2112).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_SelfReferencingModel_UsesOpaqueConfigAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class Category {
          public string Name { get; init; } = "";
          public Category? Parent { get; init; }
        }

        public class CategoryPerspective(IPerspectiveStore<Category> store)
          : IPerspectiveFor<Category, CategoryCreated> {
          public Category Apply(Category currentData, CategoryCreated @event) => currentData;
        }

        public record CategoryCreated : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
    await Assert.That(generated).DoesNotContain(STANDARD_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that non-collection System types (Exception), System primitives (Uri), and
  /// concrete types carrying non-polymorphic attributes are all treated as
  /// non-polymorphic - the standard configuration is used.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithSystemAndAttributedConcreteTypes_UsesStandardConfigAsync() {
    // Arrange
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        [Obsolete("attributed but concrete - not polymorphic")]
        public class LegacyInfo {
          public string Detail { get; init; } = "";
        }

        public class AuditEntry {
          public Exception? LastError { get; init; }
          public Uri? Link { get; init; }
          public LegacyInfo? Legacy { get; init; }
        }

        public class AuditPerspective(IPerspectiveStore<AuditEntry> store)
          : IPerspectiveFor<AuditEntry, AuditRecorded> {
          public AuditEntry Apply(AuditEntry currentData, AuditRecorded @event) => currentData;
        }

        public record AuditRecorded : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER);
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that a concrete class marked [JsonPolymorphic] switches the model to the
  /// polymorphic configuration (attribute-based detection, not abstractness).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithJsonPolymorphicProperty_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Text.Json.Serialization;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        [JsonPolymorphic]
        [JsonDerivedType(typeof(Circle), "circle")]
        public class Shape {
          public string Color { get; init; } = "";
        }

        public class Circle : Shape {
          public double Radius { get; init; }
        }

        public record CanvasDto {
          public Shape? MainShape { get; init; }
        }

        public class CanvasPerspective(IPerspectiveStore<CanvasDto> store)
          : IPerspectiveFor<CanvasDto, CanvasSaved> {
          public CanvasDto Apply(CanvasDto currentData, CanvasSaved @event) => currentData;
        }

        public record CanvasSaved : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// Test that a [JsonIgnore] abstract property does NOT switch the model to the
  /// polymorphic configuration (ignored properties are excluded from detection).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ModelWithJsonIgnoredAbstractProperty_UsesStandardConfigAsync() {
    // Arrange
    const string source = """
        using System.Text.Json.Serialization;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDto {
          public string Number { get; init; } = "";

          [JsonIgnore]
          public PaymentMethod? CachedPayment { get; init; }
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER);
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_CONFIG_MARKER);
  }

  #endregion

  #region Record models classify on their declared shape

  /// <summary>
  /// A record model is classified by the properties its author declared, exactly as the equivalent
  /// class model is.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A record carries a compiler-generated <c>EqualityContract</c> of type <c>System.Type</c>, and
  /// <c>System.Type</c> is an abstract class. Read as a declared property, it answered "polymorphic"
  /// on the first member of every record before the detector reached anything the author wrote, so
  /// <c>record</c> versus <c>class</c> silently decided how the document was stored.
  /// </para>
  /// <para>
  /// That mattered far beyond the snippet chosen. The polymorphic path maps the document as a single
  /// opaque column, so nothing inside it is a mapped property: no extraction to build an index over,
  /// nothing for the containment rewrite to recognize, and nowhere to attach a value conversion. A
  /// record model was therefore excluded from every one of those, while an identical class model was
  /// not, and the framework's own sample models are records.
  /// </para>
  /// <para>
  /// The rule that settles it is the one both serializers already use: only public properties are
  /// mapped, so only a public property can make a document polymorphic. <c>EqualityContract</c> is
  /// protected and is serialized by nothing.
  /// </para>
  /// </remarks>
  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("record")]
  [Arguments("class")]
  public async Task AModelOfSimplePropertiesUsesStandardConfigAsync(string declaration) {
    // Arrange
    var source = $$"""
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public {{declaration}} OrderDto {
          public string Name { get; init; } = "";
          public int Quantity { get; init; }
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER)
      .Because($"a {declaration} of a string and an int holds nothing polymorphic, and how it is "
        + "stored has to follow from what the author declared rather than from which keyword "
        + "they declared it with");
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_CONFIG_MARKER);
  }

  /// <summary>
  /// A record that really does hold a polymorphic member is still classified polymorphic, so the
  /// rule above narrows the question rather than answering it away.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task ARecordHoldingAnAbstractPropertyIsStillPolymorphicAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public record OrderDto {
          public PaymentMethod? Payment { get; init; }
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("the declared property is genuinely abstract, which is the thing the detection is "
        + "for; only the compiler-generated member stopped counting");
  }

  /// <summary>
  /// A non-public property is not evidence either way, because neither serializer maps one.
  /// </summary>
  /// <remarks>
  /// The general form of the <c>EqualityContract</c> case. Reported separately so the rule is pinned
  /// as a rule rather than as a special case for records.
  /// </remarks>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task ANonPublicPropertyDoesNotMakeAModelPolymorphicAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDto {
          public string Reference { get; init; } = "";
          protected PaymentMethod? Hidden { get; init; }
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER)
      .Because("a protected property reaches neither the JSON document nor the mapped model, so it "
        + "cannot be what decides how the document is stored");
  }

  #endregion

  #region Polymorphic detection on class models

  // Every case below uses a CLASS model on purpose, which it no longer strictly has to: a record
  // model is now classified on its declared properties like any other. Left as classes because the
  // cases are about the shape of a property's type rather than about the keyword the model was
  // declared with, and AModelOfSimplePropertiesUsesStandardConfigAsync covers that separately.

  /// <summary>
  /// A List of an abstract element type is polymorphic: the element type is what has to be
  /// inspected, not the List itself.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithListOfAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDto {
          public List<PaymentMethod> Methods { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("ComplexProperty().ToJson() cannot round-trip a list of an abstract element type");
  }

  /// <summary>
  /// A concrete nested class that itself holds an abstract property makes the model polymorphic:
  /// the detection has to descend through the concrete type, not stop at it.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithNestedTypeHoldingAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public class OrderDto {
          public OrderDetails Details { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("polymorphism one level down is still polymorphism when the whole graph is serialized");
  }

  /// <summary>
  /// Dictionary is not one of the collection shapes the element-type helper recognizes, so an
  /// abstract value type still has to be found some other way.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithDictionaryOfAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDto {
          public Dictionary<string, PaymentMethod> ByName { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("an abstract value type inside a map still cannot round-trip through ToJson()");
  }

  /// <summary>
  /// A generic type argument that is itself a concrete wrapper holding an abstract property is
  /// detected recursively through the argument scan.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithDictionaryOfWrapperType_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public class OrderDto {
          public Dictionary<string, OrderDetails> ByRegion { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("a wrapper reached only through a map value still has to be descended into");
  }

  /// <summary>
  /// A concrete (non-abstract) class carrying [JsonPolymorphic] is polymorphic by declaration:
  /// abstractness is not the only signal.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithJsonPolymorphicProperty_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Text.Json.Serialization;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        [JsonPolymorphic]
        [JsonDerivedType(typeof(Circle), "circle")]
        public class Shape {
          public string Color { get; init; } = "";
        }

        public class Circle : Shape {
          public double Radius { get; init; }
        }

        public class CanvasDto {
          public Shape? MainShape { get; init; }
        }

        public class CanvasPerspective(IPerspectiveStore<CanvasDto> store)
          : IPerspectiveFor<CanvasDto, CanvasSaved> {
          public CanvasDto Apply(CanvasDto currentData, CanvasSaved @event) => currentData;
        }

        public record CanvasSaved : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("a declared type hierarchy round-trips through the discriminator, not ToJson()");
  }

  /// <summary>
  /// A set-typed collection of an abstract element is polymorphic even though HashSet is not one
  /// of the recognized collection shapes: the abstract element is only reachable by inspecting
  /// the closed generic type's own type arguments.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithSetOfAbstract_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDto {
          public HashSet<PaymentMethod> Methods { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("an unrecognized collection shape must not become a blind spot that routes an abstract element back to ToJson()");
  }

  /// <summary>
  /// The same unrecognized collection shape closed over a concrete element that itself holds an
  /// abstract property: the type argument has to be descended into, not just tested for
  /// abstractness.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithSetOfWrapperType_UsesPolymorphicConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public abstract class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public class OrderDto {
          public HashSet<OrderDetails> Details { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(POLYMORPHIC_CONFIG_MARKER)
      .Because("a concrete type argument can still carry polymorphism one level further down");
  }

  /// <summary>
  /// The counterpart: an equivalent class model whose whole graph is concrete stays on the
  /// standard configuration, so the marker above is not something every class model produces.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ClassModelWithConcreteGraph_UsesStandardConfigAsync() {
    // Arrange
    const string source = """
        using System.Collections.Generic;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public class PaymentMethod {
          public string Name { get; init; } = "";
        }

        public class OrderDetails {
          public PaymentMethod? Payment { get; init; }
        }

        public class OrderDto {
          public List<PaymentMethod> Methods { get; init; } = new();
          public HashSet<PaymentMethod> MethodSet { get; init; } = new();
          public Dictionary<string, OrderDetails> ByRegion { get; init; } = new();
          public HashSet<OrderDetails> DetailSet { get; init; } = new();
          public OrderDetails Details { get; init; } = new();
        }

        public class OrderPerspective(IPerspectiveStore<OrderDto> store)
          : IPerspectiveFor<OrderDto, OrderPlaced> {
          public OrderDto Apply(OrderDto currentData, OrderPlaced @event) => currentData;
        }

        public record OrderPlaced : IEvent;
        """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(source);

    // Assert
    var generated = GeneratorTestHelper.GetGeneratedSource(result, GENERATED_FILE);
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains(STANDARD_CONFIG_MARKER);
    await Assert.That(generated).DoesNotContain(POLYMORPHIC_CONFIG_MARKER)
      .Because("the same shapes without an abstract or [JsonPolymorphic] type must stay on ToJson()");
  }

  #endregion

  /// <summary>
  /// Runs the generator against source compiled into an assembly with the given name.
  /// Used to verify the library-assembly self-exclusion gate.
  /// </summary>
  private static GeneratorDriverRunResult _runGeneratorWithAssemblyName(string source, string assemblyName) {
    var syntaxTree = CSharpSyntaxTree.ParseText(source);

    var references = new List<MetadataReference> {
      SharedMetadataReferences.FromFile(typeof(object).Assembly.Location),
      SharedMetadataReferences.FromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
      SharedMetadataReferences.FromFile(System.Reflection.Assembly.Load("netstandard").Location),
      SharedMetadataReferences.FromFile(typeof(Whizbang.Core.IEvent).Assembly.Location)
    };

    var compilation = CSharpCompilation.Create(
        assemblyName: assemblyName,
        syntaxTrees: [syntaxTree],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    var driver = CSharpGeneratorDriver.Create(new EFCorePerspectiveConfigurationGenerator());
    driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);
    return driver.GetRunResult();
  }
}
