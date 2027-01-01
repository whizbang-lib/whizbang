// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Generators;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2686: a declared <c>ColumnName</c> with upper-case letters names the column PostgreSQL stores for it
/// written bare, ASCII letters folded to lower case, everywhere a generator turns it into an identifier: the EF
/// model's column and shadow property, its indexes, the query-routing registration, the runner's physical-field
/// registration, both drivers' schemas, the fan-out key column and the stored-form rename. The declared case never
/// matters, so a mixed-case <c>ColumnName</c> never compiles into a model that fails at its first query.
/// </summary>
/// <remarks>
/// Every column name declared here (<c>OrderTotal</c>, <c>CustomerName</c>, <c>EmbeddingVec</c>, <c>PictureVec</c>,
/// <c>KindTag</c>) appears nowhere else in the source, so a generated file that still holds one has let the declared
/// case through.
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields#column-names</docs>
/// <tests>src/Whizbang.Generators.Shared/Utilities/PostgresIdentifiers.cs</tests>
public class MixedCaseColumnNameGenerationTests {
  private static readonly string[] _declared = ["OrderTotal", "CustomerName", "EmbeddingVec", "PictureVec", "KindTag"];

  private const string MODEL = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record MixedNoted : IEvent;

    public abstract class Shape {
      public string Label { get; init; } = "";
    }

    [PerspectiveIndex("Total", "Customer")]
    public record MixedModel {
      [StreamId]
      public Guid Id { get; init; }

      [PhysicalField(ColumnName = "OrderTotal")]
      [Indexed]
      public decimal Total { get; init; }

      [PhysicalField(ColumnName = "CustomerName", MaxLength = 50, Unique = true)]
      public string? Customer { get; init; }

      [VectorField(3, ColumnName = "EmbeddingVec")]
      [Indexed]
      public float[]? Embedding { get; init; }

      public Shape? Outline { get; init; }

      [PolymorphicDiscriminator(ColumnName = "KindTag")]
      public string Kind { get; init; } = "";
    }

    public class MixedPerspective : IPerspectiveFor<MixedModel, MixedNoted> {
      public MixedModel Apply(MixedModel currentData, MixedNoted @event) => currentData;
    }

    [PerspectiveStorage(FieldStorageMode.Split)]
    public record SharedMixedModel {
      [StreamId]
      public Guid Id { get; init; }

      [VectorField(3, Shared = true, ColumnName = "PictureVec")]
      public float[]? Picture { get; init; }
    }

    public class SharedMixedPerspective : IPerspectiveFor<SharedMixedModel, MixedNoted> {
      public SharedMixedModel Apply(SharedMixedModel currentData, MixedNoted @event) => currentData;
    }

    [WhizbangDbContext]
    public class MixedDbContext : DbContext {
      public MixedDbContext(DbContextOptions<MixedDbContext> options) : base(options) { }
    }
    """;

  private static async Task _declaredCaseNeverLeaksAsync(string generated, string where) {
    foreach (var declared in _declared) {
      await Assert.That(generated).DoesNotContain(declared)
        .Because($"{where} names the column {declared.ToLowerInvariant()}, the name PostgreSQL stores");
    }
  }

  // ===== The helper every path uses =====

  [Test]
  [Arguments(null, "OrderTotal", "order_total")]
  [Arguments("OrderTotal", "Total", "ordertotal")]
  [Arguments("order_total", "Total", "order_total")]
  [Arguments("cafÉ_X", "Total", "cafÉ_x")]
  public async Task ColumnName_IsTheDeclaredNameFolded_OrTheSnakeCaseOfThePropertyAsync(
      string? declared, string property, string expected) {
    await Assert.That(PostgresIdentifiers.ColumnName(declared, property)).IsEqualTo(expected);
  }

  [Test]
  [Arguments("OrderTotal", "ordertotal")]
  [Arguments("order", "order")]
  [Arguments("cafÉ_X", "cafÉ_x")]
  public async Task Fold_LowersAsciiLettersOnly_AsTheParserDoesAsync(string name, string expected) {
    await Assert.That(PostgresIdentifiers.Fold(name)).IsEqualTo(expected);
  }

  // ===== EF Core: the model configuration =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCoreModel_MapsTheFoldedColumn_AndNamesItsShadowPropertyByItAsync() {
    var result = GeneratorTestHelper.RunGenerator<EFCorePerspectiveConfigurationGenerator>(MODEL);
    var model = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangModelBuilderExtensions.g.cs")!;

    await Assert.That(model).Contains("entity.Property<decimal>(\"ordertotal\")");
    await Assert.That(model).Contains(".HasColumnName(\"ordertotal\")");
    await Assert.That(model).Contains(".HasColumnName(\"customername\")");
    await Assert.That(model).Contains("entity.HasIndex(\"ordertotal\")");
    await Assert.That(model).Contains(".HasDatabaseName(\"ix_wh_per_mixed_ordertotal\")");
    await Assert.That(model).Contains("entity.HasIndex(\"embeddingvec\")");
    await Assert.That(model).Contains(".HasColumnName(\"picturevec_hash\")");
    await Assert.That(model).Contains("entity.Property<global::System.String>(\"kindtag\")");
    await _declaredCaseNeverLeaksAsync(model, "the EF model");
  }

  // ===== EF Core: the registration and the schema =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task EFCoreRegistration_RoutesQueriesToTheFoldedColumn_AndTheSchemaNamesItAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    var all = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(all).Contains("PhysicalFieldRegistry.Register<global::TestApp.MixedModel>(\"Total\", \"ordertotal\"");
    await Assert.That(all).Contains("PhysicalFieldRegistry.Register<global::TestApp.SharedMixedModel>(\"Picture\", \"picturevec\"");
    await Assert.That(all).Contains("conname = 'ck_wh_per_mixed_customername_len'")
      .Because("PostgreSQL stores the unquoted constraint name folded, so the guard that looks it up has to as well");
    await Assert.That(all).Contains("idx_mixed_ordertotal");
    await _declaredCaseNeverLeaksAsync(all, "the EF registration and schema");
  }

  // ===== The perspective runner =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Runner_RegistersTheFoldedColumnAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(MODEL);
    var runner = GeneratorTestHelper.GetGeneratedSource(result, "MixedPerspectiveRunner.g.cs")!;
    var split = GeneratorTestHelper.GetGeneratedSource(result, "SharedMixedPerspectiveRunner.g.cs")!;

    await Assert.That(runner).Contains("\"Total\", \"ordertotal\", global::Whizbang.Core.Perspectives.FieldStorageMode.");
    await Assert.That(split).Contains("\"Picture\", \"picturevec\", global::Whizbang.Core.Perspectives.FieldStorageMode.Split");
    await _declaredCaseNeverLeaksAsync(runner, "the runner");
    await _declaredCaseNeverLeaksAsync(split, "the Split runner");
  }

  // ===== Dapper: the schema =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task DapperSchema_NamesTheFoldedColumnAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(MODEL);
    var schema = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveSchemas.g.sql.cs")!;

    await Assert.That(schema).Contains("\"\"ordertotal\"\"");
    await _declaredCaseNeverLeaksAsync(schema, "the Dapper schema");
  }

  // ===== Fan-out =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task FanOut_KeyColumn_IsTheFoldedColumnAsync() {
    const string source = """
        using System;
        using System.Linq.Expressions;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public sealed class OrderSummary {
          [PhysicalField(ColumnName = "RegionKey")]
          [Indexed]
          public Guid RegionId { get; init; }

          public string RegionName { get; init; } = "";
        }

        public sealed record RegionRenamed(string Name) : IEvent;

        public sealed record Spec<T>(Expression<Action<ICollectiveSetters<T>>> Setters) : ICollectiveSpec<T> where T : class;

        public class OrderSummaryProjection : IPerspectiveFanOutFor<OrderSummary, RegionRenamed> {
          public static FanOutKey<OrderSummary> Targets => FanOut.By<OrderSummary>(o => o.RegionId);

          public ICollectiveSpec<OrderSummary> Apply(RegionRenamed e) =>
            new Spec<OrderSummary>(s => s.SetProperty(o => o.RegionName, e.Name));
        }
        """;

    var result = GeneratorTestHelper.RunGenerator<PerspectiveFanOutDiscoveryGenerator>(source);
    var code = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveFanOutRegistry.g.cs");

    await Assert.That(code).Contains("KeyColumn: \"regionkey\"");
    await Assert.That(code).DoesNotContain("RegionKey");
  }

  // ===== Stored form =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task StoredForm_ARenamedPropertyWithAMixedCaseColumn_LeavesTheColumnAloneAsync() {
    const string source = """
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;

        namespace TestApp;

        public record ItemEvent : IEvent;

        public record ItemModel {
          [StreamId]
          public Guid Id { get; init; }

          [PhysicalField(ColumnName = "FixedCol")]
          [StoredForm(PreviousName = "Old")]
          public string Kept { get; init; } = "";
        }

        public class ItemPerspective : IPerspectiveFor<ItemModel, ItemEvent> {
          public ItemModel Apply(ItemModel currentData, ItemEvent @event) => currentData;
        }

        [Whizbang.Data.EFCore.Custom.WhizbangDbContext]
        public class TestDbContext : Microsoft.EntityFrameworkCore.DbContext {
          public TestDbContext(Microsoft.EntityFrameworkCore.DbContextOptions<TestDbContext> options) : base(options) { }
        }
        """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var all = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(all).Contains("Rename(\"Kept\", \"Old\")");
    await Assert.That(all).DoesNotContain("RenameColumn(")
      .Because("a declared column name did not change with the property, whatever case it was declared in");
    await Assert.That(all).DoesNotContain("FixedCol");
  }
}
