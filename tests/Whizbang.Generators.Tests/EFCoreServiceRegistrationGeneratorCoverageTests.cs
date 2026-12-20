// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Coverage tests for <see cref="Whizbang.Data.EFCore.Postgres.Generators.EFCoreServiceRegistrationGenerator"/>
/// targeting branches not exercised by the main test suite: duplicate-hint generator error
/// diagnostics, [WhizbangDbContext] Schema/ConnectionStringName named arguments,
/// namespace-derived schema names (API/Worker suffixes), keyed perspective↔DbContext matching,
/// PhysicalField Unique/ColumnName extraction, VectorField named-argument extraction,
/// array/unknown Postgres column-type mapping, non-lens generic constructor parameters, the
/// no-perspective schema-extension path, and the &gt;2000-dimension vector index skip.
/// </summary>
/// <tests>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</tests>
[Category("SourceGenerators")]
public class EFCoreServiceRegistrationGeneratorCoverageTests {

  /// <summary>
  /// The snippet loader refuses and says why when the assembly it reads carries no snippets.
  /// The generator can never hand it such an assembly — the snippets are its own embedded
  /// resources — so the failure arm is asserted against the contract rather than driven through
  /// a compilation.
  /// </summary>
  [Test]
  public async Task TryLoadRegistrationSnippets_AssemblyWithoutSnippets_ReportsEFCORE999AndRefusesAsync() {
    var reported = new List<Diagnostic>();

    var loaded = Whizbang.Data.EFCore.Postgres.Generators.EFCoreServiceRegistrationGenerator.TryLoadRegistrationSnippets(
      reported.Add,
      out var infrastructureSnippet,
      out var perspectiveSnippet,
      out _,
      typeof(object).Assembly);

    await Assert.That(loaded).IsFalse()
      .Because("emitting registration code without the snippets would put the error marker in the generated file");
    await Assert.That(infrastructureSnippet).IsEmpty();
    await Assert.That(perspectiveSnippet).IsEmpty();
    await Assert.That(reported.Select(d => d.Id)).Contains("EFCORE999");
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
  }

  /// <summary>
  /// A null argument to the params-array constructor is legal C# and binds as a null array
  /// constant. Reading its Values throws, so the generator used to fault on it; it now reads as
  /// no keys and generation proceeds.
  /// </summary>
  [Test]
  public async Task Generator_WithNullKeysArgument_GeneratesWithoutFaultingAsync() {
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace NullKeysApp {
        [WhizbangDbContext(null)]
        public class NullKeysDbContext : DbContext { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty()
      .Because("a null keys argument names no keys; it is not a generator fault");
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("NullKeysDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();
  }

  /// <summary>The same loader reads this generator's own snippets, which is the path every
  /// generated registration file takes.</summary>
  [Test]
  public async Task TryLoadRegistrationSnippets_OwnAssembly_ReturnsBothSnippetsAsync() {
    var reported = new List<Diagnostic>();

    var loaded = Whizbang.Data.EFCore.Postgres.Generators.EFCoreServiceRegistrationGenerator.TryLoadRegistrationSnippets(
      reported.Add,
      out var infrastructureSnippet,
      out var perspectiveSnippet,
      out var blockSnippets);

    await Assert.That(loaded).IsTrue();
    await Assert.That(reported).IsEmpty();
    await Assert.That(infrastructureSnippet).IsNotEmpty();
    await Assert.That(perspectiveSnippet).IsNotEmpty();
    await Assert.That(blockSnippets.All.Where(string.IsNullOrEmpty)).IsEmpty()
      .Because("#2382: every registration kind of the block comes from a snippet of its own");
  }

  // Minimal perspective boilerplate (class model per coverage-test conventions - records
  // classify polymorphic via compiler-generated EqualityContract in other generators).
  private const string PERSPECTIVE_SNIPPET = """
    public record CoverageEvent : IEvent;

    public class CoverageModel {
      public string Id { get; set; } = "";
    }

    public class CoveragePerspective : IPerspectiveFor<CoverageModel, CoverageEvent> {
      public CoverageModel Apply(CoverageModel currentData, CoverageEvent eventData) => currentData;
    }
    """;

  #region Generator error diagnostics (duplicate hint names)

  /// <summary>
  /// Two [WhizbangDbContext] classes with the SAME class name in different namespaces force
  /// AddSource to be called twice with an identical hint name inside each source-output
  /// callback. The resulting ArgumentException must be swallowed by the generator's own
  /// try/catch and surfaced as EFCORE997 (partial class), EFCORE995 (schema extensions), and
  /// EFCORE994 (turnkey extensions) error diagnostics instead of crashing the compilation.
  /// The registration-metadata callback uses fixed hint names, so EFCORE996 must NOT fire.
  /// </summary>
  [Test]
  public async Task Generator_WithDuplicateDbContextClassNames_ReportsGeneratorErrorDiagnosticsAsync() {
    // Arrange - same class name "DupDbContext" in two namespaces => duplicate hint names
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace AppOne {
        [WhizbangDbContext]
        public class DupDbContext : DbContext { }
      }

      namespace AppTwo {
        [WhizbangDbContext]
        public class DupDbContext : DbContext { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - first context still generated before the collision
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("DupDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    // Each per-DbContext callback reports its own error diagnostic
    var efcore997 = result.Diagnostics.FirstOrDefault(d => d.Id == "EFCORE997");
    await Assert.That(efcore997).IsNotNull();
    await Assert.That(efcore997!.Severity).IsEqualTo(DiagnosticSeverity.Error);

    var efcore995 = result.Diagnostics.FirstOrDefault(d => d.Id == "EFCORE995");
    await Assert.That(efcore995).IsNotNull();
    await Assert.That(efcore995!.Severity).IsEqualTo(DiagnosticSeverity.Error);

    var efcore994 = result.Diagnostics.FirstOrDefault(d => d.Id == "EFCORE994");
    await Assert.That(efcore994).IsNotNull();
    await Assert.That(efcore994!.Severity).IsEqualTo(DiagnosticSeverity.Error);

    // Registration metadata uses fixed hint names - no duplicate, no error
    var efcore996 = result.Diagnostics.FirstOrDefault(d => d.Id == "EFCORE996");
    await Assert.That(efcore996).IsNull();
  }

  #endregion

  #region [WhizbangDbContext] Schema / ConnectionStringName named arguments

  /// <summary>
  /// <c>[WhizbangDbContext(42)]</c> names a real attribute with an argument that matches none of its
  /// constructors, so Roslyn binds the attribute TYPE but hands the generator an attribute with zero
  /// constructor arguments. Discovery still recognizes the context — it matches on the attribute
  /// class — so key extraction runs against that empty argument list and must answer "no keys"
  /// (falling back to the default unnamed key) rather than index position 0.
  /// </summary>
  /// <remarks>
  /// A generator that reached for <c>ConstructorArguments[0]</c> here would throw inside the Roslyn
  /// pipeline, and a throwing generator does not fail one file — it fails the whole compilation with
  /// an unhandled-exception diagnostic and emits none of its output, so a single mistyped attribute
  /// argument would take every other DbContext's registration down with it. This is the state the IDE
  /// runs the generator in constantly: the argument is mid-edit and does not bind yet.
  /// </remarks>
  [Test]
  public async Task Generator_WithUnbindableDbContextAttributeArgument_FallsBackToTheDefaultKeyAsync() {
    // Arrange - 42 matches no WhizbangDbContextAttribute constructor (params string[])
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext(42)]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    await Assert.That(result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)).IsFalse()
      .Because("an argument the compiler rejected must not fault the generator; a generator exception aborts the entire compilation's generated output, not just this context");

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull()
      .Because("the context is still discovered — discovery matches on the attribute class, which bound fine — so its registration must still be generated");

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("-- Schema: testapp")
      .Because("with no usable attribute arguments the context keeps the namespace-derived schema, proving extraction returned cleanly rather than being skipped");
  }

  /// <summary>
  /// The Schema named argument on [WhizbangDbContext] must win over namespace derivation:
  /// the generated schema SQL targets the explicit schema, not one derived from "TestApp".
  /// </summary>
  [Test]
  public async Task Generator_WithExplicitSchemaProperty_UsesSchemaFromAttributeAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext(Schema = "custom_area")]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("-- Schema: custom_area")
      .Because("Schema named argument should override namespace-derived schema");
    await Assert.That(sourceText).DoesNotContain("-- Schema: testapp")
      .Because("Namespace derivation must not run when Schema is explicit");
  }

  /// <summary>
  /// An empty Schema named argument names no schema: the context keeps the namespace-derived one,
  /// exactly as when the argument is absent, rather than generating SQL against an empty schema name.
  /// </summary>
  [Test]
  public async Task Generator_WithEmptySchemaProperty_DerivesTheSchemaFromTheNamespaceAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext(Schema = "")]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("-- Schema: testapp")
      .Because("an empty Schema argument falls back to the namespace-derived schema, as an absent one does");
  }

  /// <summary>
  /// The ConnectionStringName named argument on [WhizbangDbContext] must be used as the
  /// default connection string key in BOTH generated registration paths (turnkey extension
  /// and DbContextRegistrationRegistry callback) instead of the "{classname}-db" convention.
  /// </summary>
  [Test]
  public async Task Generator_WithConnectionStringNameProperty_UsesItAsDefaultConnectionKeyAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext(ConnectionStringName = "custom-conn")]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - turnkey AddTestDbContext extension uses the explicit key
    var turnkey = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContextExtensions"));
    await Assert.That(turnkey).IsNotNull();

    var turnkeyText = turnkey!.SourceText.ToString();
    await Assert.That(turnkeyText).Contains("connectionStringName ?? \"custom-conn\"")
      .Because("ConnectionStringName named argument should replace the derived \"test-db\" default");
    await Assert.That(turnkeyText).DoesNotContain("\"test-db\"")
      .Because("Class-name derivation must not run when ConnectionStringName is explicit");

    // Registration callback path uses the same key
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
    await Assert.That(registration!.SourceText.ToString()).Contains("connectionStringNameOverride ?? \"custom-conn\"");
  }

  /// <summary>
  /// A context that names no connection string falls back to the name earlier releases derived from its
  /// class while its keys are renamed: every generated lookup (pool, notifications, -init) resolves the
  /// name through WhizbangNamingConvention.ResolveConnectionStringName with that legacy name.
  /// </summary>
  [Test]
  public async Task Generator_WithoutConnectionStringName_FallsBackToTheLegacyNameAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class OrderServiceDbContext : DbContext {
        public OrderServiceDbContext(DbContextOptions<OrderServiceDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var turnkey = result.GeneratedSources.First(s => s.HintName.Contains("OrderServiceDbContextExtensions")).SourceText.ToString();
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();
    foreach (var text in new[] { turnkey, registration }) {
      await Assert.That(text).Contains("? \"orderservice-db\" : null");
      await Assert.That(text).Contains("WhizbangNamingConvention.ResolveConnectionStringName(");
    }
    await Assert.That(registration).Contains("ResolveConnectionStringName(config, \"db\", \"orderservice-db\"");
  }

  /// <summary>
  /// Each connection takes the command timeout keyed by its own name: the pool applies
  /// Whizbang:Postgres:&lt;name&gt;:CommandTimeoutSeconds, and schema initialization passes the
  /// &lt;name&gt;-init key's value to the initializer.
  /// </summary>
  [Test]
  public async Task Generator_EachConnection_TakesItsOwnTimeoutKeyAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var turnkey = result.GeneratedSources.First(s => s.HintName.Contains("TestDbContextExtensions")).SourceText.ToString();
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();
    var schema = result.GeneratedSources.First(s => s.HintName.Contains("TestDbContext_SchemaExtensions")).SourceText.ToString();
    await Assert.That(turnkey).Contains("PostgresCommandTimeouts.Apply(config, resolvedConnectionStringKey, connStringBuilder)");
    await Assert.That(registration).Contains("PostgresCommandTimeouts.Apply(config, resolvedConnectionStringKey, connStringBuilder)");
    await Assert.That(registration).Contains("PostgresCommandTimeouts.Configured(config, initConnectionStringKey + \"-init\")");
    await Assert.That(schema).Contains("commandTimeoutSeconds ?? Whizbang.Data.Postgres.SchemaCommandTimeout.Resolve(initConnectionString)");
  }

  /// <summary>
  /// #2347: both pools the generator builds honor Whizbang:Postgres:&lt;name&gt;:TransactionPooler, so a connection
  /// behind a transaction-mode pooler stops sending DISCARD ALL on every return.
  /// </summary>
  /// <docs>operations/configuration/configuration-reference#transaction-mode-poolers</docs>
  [Test]
  public async Task Generator_EachPool_HonorsItsTransactionPoolerKeyAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var turnkey = result.GeneratedSources.First(s => s.HintName.Contains("TestDbContextExtensions")).SourceText.ToString();
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();
    await Assert.That(turnkey).Contains("PostgresTransactionPooler.Apply(config, resolvedConnectionStringKey, connStringBuilder)");
    await Assert.That(registration).Contains("PostgresTransactionPooler.Apply(config, resolvedConnectionStringKey, connStringBuilder)");
  }

  /// <summary>
  /// The derived name earlier releases used strips "DbContext" only when the class name ends with it;
  /// any other class name is lowercased with "-db" appended.
  /// </summary>
  [Test]
  public async Task Generator_ClassWithoutDbContextSuffix_FallsBackToItsLowercasedNameAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class InventoryStore : DbContext {
        public InventoryStore(DbContextOptions<InventoryStore> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();
    await Assert.That(registration).Contains("ResolveConnectionStringName(config, \"db\", \"inventorystore-db\"");
  }

  /// <summary>A context that names its connection string has no legacy name to fall back to.</summary>
  [Test]
  public async Task Generator_WithConnectionStringName_HasNoLegacyFallbackAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext(ConnectionStringName = "reporting")]
      public class ReportingDbContext : DbContext {
        public ReportingDbContext(DbContextOptions<ReportingDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();
    await Assert.That(registration).DoesNotContain("reporting-db");
    await Assert.That(registration).Contains("ResolveConnectionStringName(config, \"reporting\", null");
  }

  /// <summary>
  /// Schema initialization takes its command timeout from the initialization connection string when
  /// that string sets one (SchemaCommandTimeout.Resolve), and every schema command uses that one value
  /// rather than a fixed constant.
  /// </summary>
  [Test]
  public async Task Generator_SchemaCommands_UseTheInitConnectionStringsTimeoutAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("Whizbang.Data.Postgres.SchemaCommandTimeout.Resolve(initConnectionString)");
    await Assert.That(sourceText).DoesNotContain("SCHEMA_COMMAND_TIMEOUT_SECONDS");
  }

  /// <summary>
  /// A [WhizbangDbContext] that names no connection string reads "db" (and "db-init" for schema
  /// initialization) in both generated registration paths, whatever the class is called, matching
  /// <c>WhizbangNamingConvention.DEFAULT_CONNECTION_STRING_NAME</c>.
  /// </summary>
  [Test]
  public async Task Generator_WithoutConnectionStringName_DefaultsToDbAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class OrderServiceDbContext : DbContext {
        public OrderServiceDbContext(DbContextOptions<OrderServiceDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var turnkey = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("OrderServiceDbContextExtensions"));
    await Assert.That(turnkey).IsNotNull();
    await Assert.That(turnkey!.SourceText.ToString()).Contains("connectionStringName ?? \"db\"");

    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
    var registrationText = registration!.SourceText.ToString();
    await Assert.That(registrationText).Contains("connectionStringNameOverride ?? \"db\"");
    await Assert.That(registrationText).Contains("ResolveConnectionStringName(config, \"db\",");
    // #2917: both connections resolve through the one resolver, as the pooled and the schema-initialization roles.
    await Assert.That(registrationText).Contains("SchemaInitConnection.FromConfiguration(config, initConnectionStringKey, null, logger)");
    await Assert.That(registrationText).Contains("WhizbangConnectionStrings.Resolve(");
    await Assert.That(registrationText).Contains("ConnectionRole.Pooled, resolvedConnectionStringKey");
    await Assert.That(turnkey!.SourceText.ToString()).Contains("ConnectionRole.Pooled, resolvedConnectionStringKey");
    await Assert.That(registrationText).DoesNotContain("GetConnectionString(")
      .Because("no generated connection reads configuration around the resolver");
    await Assert.That(registrationText).DoesNotContain("?? \"orderservice-db\"")
      .Because("the derived name is only a fallback, never the default");
  }

  #endregion

  #region Namespace-derived schema names

  /// <summary>
  /// When the last namespace segment is the generic "API", the schema is derived from the
  /// second-to-last segment: "Shop.Inventory.API" derives schema "inventory".
  /// </summary>
  [Test]
  public async Task Generator_WithApiSuffixNamespace_DerivesSchemaFromSecondToLastSegmentAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace Shop.Inventory.API;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class InventoryDbContext : DbContext {
        public InventoryDbContext(DbContextOptions<InventoryDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("InventoryDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("-- Schema: inventory")
      .Because("\"Shop.Inventory.API\" should derive schema from second-to-last segment \"Inventory\"");
  }

  /// <summary>
  /// A "Worker" suffix on the last namespace segment is stripped during schema derivation:
  /// "ECommerce.InventoryWorker" derives schema "inventory".
  /// </summary>
  [Test]
  public async Task Generator_WithWorkerSuffixNamespace_StripsWorkerSuffixFromSchemaAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace ECommerce.InventoryWorker;

      {{PERSPECTIVE_SNIPPET}}

      [WhizbangDbContext]
      public class InventoryDbContext : DbContext {
        public InventoryDbContext(DbContextOptions<InventoryDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("InventoryDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("-- Schema: inventory")
      .Because("\"ECommerce.InventoryWorker\" should strip the Worker suffix and derive schema \"inventory\"");
  }

  #endregion

  #region Keyed perspective <-> DbContext matching

  /// <summary>
  /// A perspective carrying [WhizbangPerspective("catalog")] matches a DbContext keyed
  /// "catalog" (key-intersection path), while a perspective keyed "other" is excluded.
  /// Locks the IPerspectiveFor discovery + keys-array extraction + key matching pipeline.
  /// </summary>
  [Test]
  public async Task Generator_WithKeyedPerspective_IncludesDbSetOnlyForMatchingKeyAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record CatalogEvent : IEvent;

      public class CatalogModel {
        public string Id { get; set; } = "";
      }

      public class OtherModel {
        public string Id { get; set; } = "";
      }

      [WhizbangPerspective("catalog")]
      public class CatalogPerspective : IPerspectiveFor<CatalogModel, CatalogEvent> {
        public CatalogModel Apply(CatalogModel currentData, CatalogEvent eventData) => currentData;
      }

      [WhizbangPerspective("other")]
      public class OtherPerspective : IPerspectiveFor<OtherModel, CatalogEvent> {
        public OtherModel Apply(OtherModel currentData, CatalogEvent eventData) => currentData;
      }

      [WhizbangDbContext("catalog")]
      public class CatalogDbContext : DbContext {
        public CatalogDbContext(DbContextOptions<CatalogDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("CatalogDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    await Assert.That(sourceText).Contains("DbSet<PerspectiveRow<global::TestApp.CatalogModel>>")
      .Because("Perspective keyed \"catalog\" matches DbContext keyed \"catalog\"");
    await Assert.That(sourceText).DoesNotContain("OtherModel")
      .Because("Perspective keyed \"other\" must not match DbContext keyed \"catalog\"");
  }

  /// <summary>
  /// A parameterless [WhizbangPerspective] attribute yields an empty keys array, which
  /// matches the default (unnamed) DbContext key "" only.
  /// </summary>
  [Test]
  public async Task Generator_WithParameterlessPerspectiveAttribute_MatchesDefaultContextAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record CoverageEvent : IEvent;

      public class CoverageModel {
        public string Id { get; set; } = "";
      }

      [WhizbangPerspective]
      public class CoveragePerspective : IPerspectiveFor<CoverageModel, CoverageEvent> {
        public CoverageModel Apply(CoverageModel currentData, CoverageEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    await Assert.That(sourceText).Contains("DbSet<PerspectiveRow<global::TestApp.CoverageModel>>")
      .Because("Parameterless [WhizbangPerspective] should match the default DbContext key \"\"");
  }

  #endregion

  #region PhysicalField / VectorField named-argument extraction

  /// <summary>
  /// The Unique and ColumnName named arguments on [PhysicalField] are extracted: the DDL
  /// column uses the custom name instead of snake_case, and Indexed still creates the index.
  /// </summary>
  [Test]
  public async Task Generator_WithPhysicalFieldUniqueAndCustomColumnName_UsesCustomColumnNameAsync() {
    // Arrange
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record ReferenceEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public class ReferenceModel {
        [StreamId]
        public Guid Id { get; set; }

        [PhysicalField(Unique = true, ColumnName = "ext_id")]
        [Indexed]
        public string? ExternalId { get; set; }
      }

      public class ReferencePerspective : IPerspectiveFor<ReferenceModel, ReferenceEvent> {
        public ReferenceModel Apply(ReferenceModel currentData, ReferenceEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("\"\"ext_id\"\" TEXT")
      .Because("ColumnName = \"ext_id\" should override snake_case \"external_id\"");
    await Assert.That(sourceText).DoesNotContain("external_id")
      .Because("Default snake_case column name must not be emitted when ColumnName is set");
    // Default config strips the "Model" suffix: ReferenceModel => wh_per_reference
    await Assert.That(sourceText).Contains("idx_reference_ext_id")
      .Because("Indexed = true should create an index over the custom column name");
  }

  /// <summary>
  /// All [VectorField] named arguments (ColumnName, DistanceMetric, IndexType, IndexLists,
  /// Indexed) are extracted: the custom column name carries the dimensions, and a field with
  /// gets a column but no vector index.
  /// </summary>
  [Test]
  public async Task Generator_WithVectorFieldNamedArguments_AppliesCustomColumnAndIndexSettingsAsync() {
    // Arrange
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record SearchEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public class SearchModel {
        [StreamId]
        public Guid Id { get; set; }

        [VectorField(768, ColumnName = "title_vec", DistanceMetric = VectorDistanceMetric.L2, IndexType = VectorIndexType.HNSW, IndexLists = 200)]
        [Indexed]
        public float[]? TitleEmbedding { get; set; }

        [VectorField(512)]
        public float[]? BodyEmbedding { get; set; }
      }

      public class SearchPerspective : IPerspectiveFor<SearchModel, SearchEvent> {
        public SearchModel Apply(SearchModel currentData, SearchEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("\"\"title_vec\"\" vector(768)")
      .Because("ColumnName = \"title_vec\" should override snake_case and keep the dimensions");
    // Default config strips the "Model" suffix: SearchModel => wh_per_search
    await Assert.That(sourceText).Contains("idx_search_title_vec_vec")
      .Because("Indexed vector field should get a vector index over the custom column");
    await Assert.That(sourceText).Contains("\"\"body_embedding\"\" vector(512)")
      .Because("Second vector field should use default snake_case column name");
    await Assert.That(sourceText).DoesNotContain("idx_search_body_embedding_vec")
      .Because(" must suppress the vector index");
  }

  /// <summary>
  /// Vector fields above pgvector's 2000-dimension index limit still get a column, but the
  /// index is replaced by an explanatory SQL comment instead of an ivfflat index.
  /// </summary>
  [Test]
  public async Task Generator_WithVectorFieldOver2000Dimensions_SkipsVectorIndexAsync() {
    // Arrange
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record HugeVectorEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public class HugeVectorModel {
        [StreamId]
        public Guid Id { get; set; }

        [VectorField(3072)]
        [Indexed]
        public float[]? Embeddings { get; set; }
      }

      public class HugeVectorPerspective : IPerspectiveFor<HugeVectorModel, HugeVectorEvent> {
        public HugeVectorModel Apply(HugeVectorModel currentData, HugeVectorEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("vector(3072)")
      .Because("Column is still created even when dimensions exceed the index limit");
    await Assert.That(sourceText).Contains("Skipping vector index for embeddings (3072 dimensions > 2000 limit)")
      .Because("Generator should emit an explanatory comment instead of an index");
    // Default config strips the "Model" suffix: HugeVectorModel => wh_per_huge_vector
    await Assert.That(sourceText).DoesNotContain("idx_huge_vector_embeddings_vec")
      .Because("No ivfflat index may be created above 2000 dimensions");
  }

  #endregion

  #region Postgres column type mapping (arrays + unknown types)

  /// <summary>
  /// byte[], float[] and double[] physical fields map to BYTEA, REAL[] and DOUBLE PRECISION[]
  /// respectively; an unmapped type (TimeSpan) falls through to TEXT.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_MapsArrayAndUnknownTypesToPostgresTypesAsync() {
    // Arrange
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record BinaryEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public class BinaryModel {
        [StreamId]
        public Guid Id { get; set; }

        [PhysicalField]
        public byte[]? Payload { get; set; }

        [PhysicalField]
        public float[]? Scores { get; set; }

        [PhysicalField]
        public double[]? Averages { get; set; }

        [PhysicalField]
        public TimeSpan Duration { get; set; }
      }

      public class BinaryPerspective : IPerspectiveFor<BinaryModel, BinaryEvent> {
        public BinaryModel Apply(BinaryModel currentData, BinaryEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("\"\"payload\"\" BYTEA")
      .Because("byte[] should map to BYTEA");
    await Assert.That(sourceText).Contains("\"\"scores\"\" REAL[]")
      .Because("float[] (non-vector) should map to REAL[]");
    await Assert.That(sourceText).Contains("\"\"averages\"\" DOUBLE PRECISION[]")
      .Because("double[] should map to DOUBLE PRECISION[]");
    await Assert.That(sourceText).Contains("\"\"duration\"\" TEXT")
      .Because("Unmapped types (TimeSpan) should fall back to TEXT");
  }

  #endregion

  #region Non-lens generic constructor parameters

  /// <summary>
  /// Generic constructor parameters that are not Whizbang.Core.Lenses.ILensQuery must be
  /// rejected by each semantic filter: a generic class (Dictionary), a same-arity interface
  /// with a different name (IDictionary), and an ILensQuery&lt;T1, T2&gt; declared in a
  /// foreign namespace. None may produce a lens registration or a WHIZ401 diagnostic.
  /// </summary>
  [Test]
  public async Task Generator_WithNonLensQueryGenericConstructorParams_DoesNotRegisterLensQueriesAsync() {
    // Arrange
    const string source = """
      using System.Collections.Generic;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using TestApp.Fakes;

      namespace TestApp.Fakes {
        public interface ILensQuery<T1, T2> { }
      }

      namespace TestApp {
        public class ModelA {
          public string Id { get; set; } = "";
        }

        public class ModelB {
          public string Id { get; set; } = "";
        }

        // Generic class parameter - TypeKind is not Interface
        public class ConsumerOne {
          public ConsumerOne(Dictionary<string, int> lookup) { }
        }

        // Interface with 2 type args but wrong name
        public class ConsumerTwo {
          public ConsumerTwo(IDictionary<string, int> lookup) { }
        }

        // ILensQuery by name but declared outside Whizbang.Core.Lenses
        public class ConsumerThree {
          public ConsumerThree(ILensQuery<ModelA, ModelB> query) { }
        }

        [WhizbangDbContext]
        public class TestDbContext : DbContext {
          public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
        }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - registration file exists but contains no lens registrations
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();
    await Assert.That(sourceText).DoesNotContain("services.AddTransient<Whizbang.Core.Lenses.ILensQuery<")
      .Because("None of the generic parameters is a real Whizbang ILensQuery");

    // No unknown-model warning either - the parameters were rejected before model matching
    var whiz401 = result.Diagnostics.FirstOrDefault(d => d.Id == "WHIZ401");
    await Assert.That(whiz401).IsNull();
    var whiz402 = result.Diagnostics.FirstOrDefault(d => d.Id == "WHIZ402");
    await Assert.That(whiz402).IsNull();
  }

  #endregion

  #region DbContext without perspectives

  /// <summary>
  /// A [WhizbangDbContext] with zero matching perspectives still gets schema extensions, but
  /// the per-perspective entries collapse to an explanatory comment and the perspective
  /// registry JSON is the empty array literal.
  /// </summary>
  [Test]
  public async Task Generator_WithDbContextButNoPerspectives_EmitsEmptyPerspectiveEntriesAsync() {
    // Arrange - no perspective types at all
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - schema extensions still generated for core infrastructure
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext_SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();
    await Assert.That(sourceText).Contains("No perspectives found for this DbContext")
      .Because("Zero perspectives should produce the placeholder comment instead of table entries");
    await Assert.That(sourceText).Contains("const string PerspectiveRegistryJson = \"[]\";")
      .Because("Perspective registry JSON should be an empty array literal");
    await Assert.That(sourceText).DoesNotContain("CREATE TABLE IF NOT EXISTS \"\"testapp\"\".wh_per_")
      .Because("No perspective tables may be emitted");

    // Partial class still generated with the OnModelCreating override for core entities
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();
    await Assert.That(partialClass!.SourceText.ToString()).Contains("protected override void OnModelCreating(ModelBuilder modelBuilder)");
  }

  #endregion

  #region Perspective data coalescing (dotnet/efcore#38625 workaround)
  // upstream-workaround: dotnet/efcore#38625

  // EF Core 10 materializes a JSON-absent complex collection as null rather than empty. That
  // happens on every row written before a collection property was added, so a schema evolution
  // turns yesterday's rows into NullReferenceExceptions on read and PrepareToSave failures on
  // write. The generator walks each perspective model's collection graph at compile time and
  // emits `??=` statements to repair the shape on materialization.
  //
  // The walk is the interesting part: it has to reach collections nested inside complex
  // references and inside other collections' elements, skip the properties where null is a
  // legitimate value, and terminate on a model graph that refers back to itself.

  private static string _coalescerFor(string modelBody, string extraTypes = "") => $$"""
    using System.Collections.Generic;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record CoalesceEvent : IEvent;

    {{extraTypes}}

    public class CoalesceModel {
      public string Id { get; set; } = "";
    {{modelBody}}
    }

    public class CoalescePerspective : IPerspectiveFor<CoalesceModel, CoalesceEvent> {
      public CoalesceModel Apply(CoalesceModel currentData, CoalesceEvent eventData) => currentData;
    }

    [WhizbangDbContext]
    public class TestDbContext : DbContext {
      public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
    }
    """;

  private static async Task<string> _generatedCoalescerAsync(string modelBody, string extraTypes = "") {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(
      _coalescerFor(modelBody, extraTypes));
    return string.Join("\n", result.GeneratedSources.Select(g => g.SourceText.ToString()));
  }

  /// <summary>A settable, non-nullable collection is coalesced to empty.</summary>
  [Test]
  public async Task Coalescer_SettableNonNullableCollection_IsCoalescedAsync() {
    var generated = await _generatedCoalescerAsync("""
      public List<string> Tags { get; set; } = new();
    """);

    await Assert.That(generated).Contains("Tags ??=")
      .Because("an old-shape row materializes this as null, and every read of it then throws");
  }

  /// <summary>A nullable-annotated collection is left alone.</summary>
  [Test]
  public async Task Coalescer_NullableAnnotatedCollection_IsLeftAloneAsync() {
    // The annotation is the author saying null is a real state here — "no tags recorded" is
    // different from "tags recorded, and there were none". Coalescing would erase that.
    var generated = await _generatedCoalescerAsync("""
      public List<string>? Tags { get; set; }
    """);

    await Assert.That(generated).DoesNotContain("Tags ??=")
      .Because("null is a legitimate value on a nullable-annotated collection");
  }

  /// <summary>An init-only collection is not assigned post-construction.</summary>
  [Test]
  public async Task Coalescer_InitOnlyCollection_IsNotAssignedAsync() {
    // `??=` against an init-only setter is CS8852, so emitting it would break the consumer's
    // build in generated code they cannot edit.
    var generated = await _generatedCoalescerAsync("""
      public List<string> Tags { get; init; } = new();
    """);

    await Assert.That(generated).DoesNotContain("Tags ??=")
      .Because("assigning an init-only property post-construction is CS8852 — in generated code");
  }

  /// <summary>A get-only collection is not assigned either.</summary>
  [Test]
  public async Task Coalescer_GetOnlyCollection_IsNotAssignedAsync() {
    var generated = await _generatedCoalescerAsync("""
      public List<string> Tags { get; } = new();
    """);

    await Assert.That(generated).DoesNotContain("Tags ??=");
  }

  /// <summary>The walk descends through a complex reference to reach its collections.</summary>
  [Test]
  public async Task Coalescer_CollectionBehindAComplexReference_IsReachedAsync() {
    // Stopping at the top level would leave every nested collection unrepaired, which is the
    // common shape — a model with an owned address or settings object that holds a list.
    var generated = await _generatedCoalescerAsync("""
      public Settings Config { get; set; } = new();
    """, """
    public class Settings {
      public List<string> Flags { get; set; } = new();
    }
    """);

    await Assert.That(generated).Contains("Flags ??=");
  }

  /// <summary>The complex reference itself is null-guarded rather than constructed.</summary>
  [Test]
  public async Task Coalescer_ComplexReference_IsGuardedNotConstructedAsync() {
    // A null complex reference may be legitimate — only collections are repaired. Constructing
    // one would invent state the row never had.
    var generated = await _generatedCoalescerAsync("""
      public Settings Config { get; set; } = new();
    """, """
    public class Settings {
      public List<string> Flags { get; set; } = new();
    }
    """);

    await Assert.That(generated).Contains("Config is");
    await Assert.That(generated).DoesNotContain("Config ??=")
      .Because("only collections are coalesced; a null reference may be the row's real state");
  }

  /// <summary>The walk descends into a collection's complex element type.</summary>
  [Test]
  public async Task Coalescer_CollectionOfComplexElements_IsWalkedPerElementAsync() {
    var generated = await _generatedCoalescerAsync("""
      public List<Line> Lines { get; set; } = new();
    """, """
    public class Line {
      public List<string> Notes { get; set; } = new();
    }
    """);

    await Assert.That(generated).Contains("Lines ??=");
    await Assert.That(generated).Contains(".Lines) {")
      .Because("each element carries its own collections, so the repair has to run per element");
    await Assert.That(generated).Contains("Notes ??=");
  }

  /// <summary>A collection whose complex elements carry no collections gets no per-element loop.</summary>
  [Test]
  public async Task Coalescer_CollectionOfElementsWithoutCollections_EmitsNoElementLoopAsync() {
    // The element type is a model class, so the walk descends into it, but it finds nothing to
    // repair there. An empty foreach per row would be pure materialization cost.
    var generated = await _generatedCoalescerAsync("""
      public List<Line> Lines { get; set; } = new();
    """, """
    public class Line {
      public string Sku { get; set; } = "";
      public int Quantity { get; set; }
    }
    """);

    await Assert.That(generated).Contains("Lines ??=")
      .Because("the collection itself still needs repairing");
    await Assert.That(generated).DoesNotContain(".Lines) {")
      .Because("an element with no collections of its own has nothing to repair per element");
  }

  /// <summary>
  /// A collection that was itself left un-coalesced still has its elements walked, under a null
  /// guard.
  /// </summary>
  [Test]
  public async Task Coalescer_NullableCollectionOfComplexElements_IsWalkedUnderAGuardAsync() {
    // The collection stays possibly-null by the author's choice, so the foreach that repairs
    // its elements must be guarded or the repair itself throws.
    var generated = await _generatedCoalescerAsync("""
      public List<Line>? Lines { get; set; }
    """, """
    public class Line {
      public List<string> Notes { get; set; } = new();
    }
    """);

    await Assert.That(generated).DoesNotContain("Lines ??=");
    await Assert.That(generated).Contains("Notes ??=");
    await Assert.That(generated).Contains("is not null")
      .Because("walking a collection left possibly-null must be guarded, or the repair NREs");
  }

  /// <summary>A self-referencing model does not send the walker into infinite recursion.</summary>
  [Test]
  public async Task Coalescer_SelfReferencingModel_TerminatesAsync() {
    // A tree-shaped model is ordinary. Without the cycle guard the generator would recurse
    // until it died — and a generator crash takes the consumer's whole build with it.
    var generated = await _generatedCoalescerAsync("""
      public Node Root { get; set; } = new();
    """, """
    public class Node {
      public List<string> Labels { get; set; } = new();
      public Node Child { get; set; } = null!;
    }
    """);

    await Assert.That(generated).Contains("Labels ??=")
      .Because("the guard must stop the recursion without abandoning the work already found");
  }

  /// <summary>Mutually recursive models terminate too.</summary>
  [Test]
  public async Task Coalescer_MutuallyRecursiveModels_TerminateAsync() {
    var generated = await _generatedCoalescerAsync("""
      public Parent Top { get; set; } = new();
    """, """
    public class Parent {
      public List<string> ParentTags { get; set; } = new();
      public Child Kid { get; set; } = null!;
    }

    public class Child {
      public List<string> ChildTags { get; set; } = new();
      public Parent Owner { get; set; } = null!;
    }
    """);

    await Assert.That(generated).Contains("ParentTags ??=");
    await Assert.That(generated).Contains("ChildTags ??=");
  }

  /// <summary>A model with no collections emits no coalesce body at all.</summary>
  [Test]
  public async Task Coalescer_ModelWithNoCollections_EmitsNoDataBlockAsync() {
    // The registration is emitted for every model, so a model with nothing to repair must not
    // carry a dead `var data = row.Data;` block into generated output.
    var generated = await _generatedCoalescerAsync("""
      public int Count { get; set; }
    """);

    await Assert.That(generated).DoesNotContain("var data = row.Data;")
      .Because("nothing to coalesce means nothing to emit");
  }

  /// <summary>The scope extensions collection is coalesced for every model regardless.</summary>
  [Test]
  public async Task Coalescer_ScopeExtensions_AreAlwaysCoalescedAsync() {
    // Scope lives on the row rather than the model, so it needs the same repair on every
    // perspective — including the ones whose own model has no collections at all.
    var generated = await _generatedCoalescerAsync("""
      public int Count { get; set; }
    """);

    await Assert.That(generated).Contains("row.Scope.Extensions ??=");
  }

  /// <summary>Arrays are coalesced the same way lists are.</summary>
  [Test]
  public async Task Coalescer_ArrayProperty_IsCoalescedAsync() {
    var generated = await _generatedCoalescerAsync("""
      public string[] Codes { get; set; } = [];
    """);

    await Assert.That(generated).Contains("Codes ??=");
  }

  /// <summary>The generated coalescer compiles — it is emitted into the consumer's build.</summary>
  [Test]
  public async Task Coalescer_GeneratedCodeHasNoCompilationErrorsAsync() {
    // The whole risk of emitting statements from a symbol walk is producing code that does not
    // build, in a file the consumer cannot edit.
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(_coalescerFor("""
      public List<Line> Lines { get; set; } = new();
      public List<string>? Optional { get; set; }
      public Settings Config { get; set; } = new();
    """, """
    public class Line {
      public List<string> Notes { get; set; } = new();
    }

    public class Settings {
      public List<string> Flags { get; set; } = new();
    }
    """));

    await Assert.That(result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)).IsFalse();
  }

  /// <summary>The walk stops descending once the model graph is nested past the depth cap.</summary>
  [Test]
  public async Task Coalescer_ModelNestedPastTheDepthCap_StopsDescendingAsync() {
    // The cycle guard only stops a type that repeats on the path. A long chain of DISTINCT
    // types has no repeat to catch, so without the depth cap the walk would keep emitting an
    // ever-deeper nest of foreach/if statements into a file the consumer cannot edit. The cap
    // is eight levels below the model root: the eighth level is still repaired, the ninth is
    // not — and the first half of that is what proves the walk really descended that far.
    var generated = await _generatedCoalescerAsync("""
      public Level1 Chain { get; set; } = new();
    """, """
    public class Level1 { public Level2 Next { get; set; } = new(); }
    public class Level2 { public Level3 Next { get; set; } = new(); }
    public class Level3 { public Level4 Next { get; set; } = new(); }
    public class Level4 { public Level5 Next { get; set; } = new(); }
    public class Level5 { public Level6 Next { get; set; } = new(); }
    public class Level6 { public Level7 Next { get; set; } = new(); }
    public class Level7 { public Level8 Next { get; set; } = new(); }

    public class Level8 {
      public List<string> InsideCap { get; set; } = new();
      public Level9 Next { get; set; } = new();
    }

    public class Level9 {
      public List<string> PastCap { get; set; } = new();
    }
    """);

    await Assert.That(generated).Contains("InsideCap ??=")
      .Because("the walk must reach the deepest level still inside the cap, or the cap is not what stopped it");
    await Assert.That(generated).DoesNotContain("PastCap ??=")
      .Because("past the cap the walk must stop, or a deep model graph emits unbounded generated code");
  }

  #endregion

  #region Open generic perspective (model type is an unbound type parameter)

  /// <summary>
  /// A perspective that declares its model as an open type parameter - the generic base class
  /// pattern - has no named model symbol to read [PhysicalField] properties from. Physical-field
  /// extraction must yield nothing for it rather than dereferencing the type parameter, and the
  /// closed perspective sharing that base must still get its own physical column.
  /// </summary>
  [Test]
  public async Task Generator_WithOpenGenericPerspectiveBase_ExtractsNoPhysicalFieldsForItAsync() {
    // Arrange - a generic base perspective plus a closed subclass over a model with a physical field
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record CoverageEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public class ClosedModel {
        [StreamId]
        public Guid Id { get; set; }

        [PhysicalField(ColumnName = "ext_id")]
        public string? ExternalId { get; set; }
      }

      public abstract class SharedPerspectiveBase<TModel> : IPerspectiveFor<TModel, CoverageEvent>
          where TModel : class {
        public abstract TModel Apply(TModel currentData, CoverageEvent eventData);
      }

      public class ClosedPerspective : SharedPerspectiveBase<ClosedModel> {
        public override ClosedModel Apply(ClosedModel currentData, CoverageEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - the generator survived the open type parameter
    await Assert.That(result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)).IsFalse()
      .Because("an unbound model type parameter must not fault the generator");

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();
    var ddl = schemaExtensions!.SourceText.ToString();

    // The closed model's physical field still becomes a column - proves the extraction ran at all
    await Assert.That(ddl).Contains("\"\"ext_id\"\" TEXT")
      .Because("the closed sibling's physical field must still reach the DDL");

    // The open perspective was discovered too, so its model went through the same extraction
    var openHeader = ddl.IndexOf("(model: TModel)", StringComparison.Ordinal);
    await Assert.That(openHeader).IsGreaterThan(-1)
      .Because("the open base must be discovered, or nothing proves its model reached field extraction");

    // ...and contributed no physical columns of its own
    var openTable = ddl[openHeader..ddl.IndexOf(");", openHeader, StringComparison.Ordinal)];
    await Assert.That(openTable).DoesNotContain("ext_id")
      .Because("a type parameter has no properties, so it must contribute no physical columns");
  }

  #endregion
}
