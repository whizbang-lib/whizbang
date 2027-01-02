// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using Whizbang.Generators.Tests;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Tests for EFCoreServiceRegistrationGenerator attribute-based DbContext discovery.
/// Validates attribute discovery, key matching, and generated code structure.
/// </summary>
public partial class EFCoreServiceRegistrationGeneratorTests {
  [System.Text.RegularExpressions.GeneratedRegex(@"services\.AddDbContext<")]
  private static partial System.Text.RegularExpressions.Regex _addDbContextPattern();

  [System.Text.RegularExpressions.GeneratedRegex(@"UseWhizbangFunctions\(\)")]
  private static partial System.Text.RegularExpressions.Regex _useWhizbangFunctionsPattern();


  // Perspective boilerplate required for generator to produce output
  // NOTE: The perspective MUST implement IPerspectiveFor<TModel, TEvent> interface(s)
  // for the EFCorePerspectiveAssociationGenerator to detect it
  private const string PERSPECTIVE_BOILERPLATE = """
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;

    // Test event
    public record TestEvent : IEvent;

    // Test model
    public record TestModel {
      public string Id { get; init; } = "";
    }

    // Test perspective implementing IPerspectiveFor interface for generator detection
    // The Apply method signature must match the interface: TModel Apply(TModel currentData, TEvent eventData)
    public class TestPerspective : IPerspectiveFor<TestModel, TestEvent> {
      private readonly IPerspectiveStore<TestModel> _store;

      public TestPerspective(IPerspectiveStore<TestModel> store) {
        _store = store;
      }

      // Interface requires non-nullable TModel first parameter
      public TestModel Apply(TestModel currentData, TestEvent eventData) {
        return currentData with { Id = "updated" };
      }
    }

    """;

  #region Attribute Discovery Tests

  /// <summary>
  /// Test that a DbContext with [WhizbangDbContext] attribute is discovered.
  /// Explicit opt-in is required for DbContext participation.
  /// </summary>
  [Test]
  public async Task Generator_WithWhizbangDbContextAttribute_DiscoversDbContextAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should generate partial class for TestDbContext
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    // Should generate registration metadata
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
  }

  /// <summary>
  /// #2201: the generated model registration is keyed by its assembly and declares the models it registers for each
  /// DbContext, so every assembly's models are registered and a model two assemblies share is reported.
  /// </summary>
  [Test]
  public async Task Generator_ModelRegistration_IsKeyedByItsAssembly_AndDeclaresItsModelsAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var registration = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();

    await Assert.That(registration).Contains(
      "ModelRegistrationRegistry.RegisterModels(typeof(GeneratedModelRegistration).Assembly.GetName().Name!, [");
    await Assert.That(registration).Contains("(typeof(global::TestApp.TestDbContext), typeof(global::TestApp.TestModel)),");
  }

  /// <summary>
  /// Issue #697: the perspective registry key for a NESTED model is the CLR form (Outer+Model),
  /// from TypeNameUtilities.BuildClrTypeName, which the runtime mirrors with
  /// TypeNameFormatter.FormatClrTypeName. The display-string form (Outer.Model) matched nothing
  /// at startup and left row retention silently un-enrolled for every nested model.
  /// </summary>
  [Test]
  public async Task Generator_NestedModel_RegistryKeyIsTheClrFormAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record OwnedEvent : IEvent;

      public static class Owner {
        public record Model {
          public string Id { get; init; } = "";
        }
      }

      public class OwnerPerspective : IPerspectiveFor<Owner.Model, OwnedEvent> {
        public Owner.Model Apply(Owner.Model currentData, OwnedEvent eventData) => currentData;
      }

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
    var registryLine = schemaExtensions!.SourceText.ToString()
      .Split('\n')
      .FirstOrDefault(l => l.Contains("PerspectiveRegistryJson =", StringComparison.Ordinal));
    await Assert.That(registryLine).IsNotNull();
    await Assert.That(registryLine).Contains("TestApp.Owner+Model")
      .Because("the registry key is the CLR form, '+' for the nesting, the form the runtime looks up");
    await Assert.That(registryLine).DoesNotContain("TestApp.Owner.Model")
      .Because("a display-string key matches nothing at runtime (issue #697)");
  }

  /// <summary>
  /// Issue #1483: the registry entry for a model names the perspective that folds it, in the CLR form
  /// its cursors and snapshots are keyed by, one entry per perspective. The SQL that evicts a model's row
  /// has only the model's table; this is how it finds whose cursors and snapshots the row leaves behind.
  /// </summary>
  [Test]
  public async Task Generator_RegistryEntries_CarryEachPerspectiveOfTheModelInClrFormAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record SharedEvent : IEvent;

      public record SharedModel {
        public string Id { get; init; } = "";
      }

      public static class Holder {
        public class NestedPerspective : IPerspectiveFor<SharedModel, SharedEvent> {
          public SharedModel Apply(SharedModel currentData, SharedEvent eventData) => currentData;
        }
      }

      public class SecondPerspective : IPerspectiveFor<SharedModel, SharedEvent> {
        public SharedModel Apply(SharedModel currentData, SharedEvent eventData) => currentData;
      }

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
    var registryLine = schemaExtensions!.SourceText.ToString()
      .Split('\n')
      .FirstOrDefault(l => l.Contains("PerspectiveRegistryJson =", StringComparison.Ordinal));
    await Assert.That(registryLine).IsNotNull();
    await Assert.That(registryLine).Contains("PerspectiveName\\\":\\\"TestApp.Holder+NestedPerspective\\\"")
      .Because("the perspective is named in the CLR form its cursors carry, '+' for the nesting");
    await Assert.That(registryLine).Contains("PerspectiveName\\\":\\\"TestApp.SecondPerspective\\\"")
      .Because("a model folded by two perspectives names both, so an eviction reaches both");
  }

  /// <summary>
  /// Test that a DbContext WITHOUT [WhizbangDbContext] attribute is NOT discovered.
  /// Explicit opt-in is required - no attribute = no participation.
  /// </summary>
  [Test]
  public async Task Generator_WithoutWhizbangDbContextAttribute_DoesNotDiscoverDbContextAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;

      namespace TestApp;

      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should NOT generate any code (no DbContext discovered)
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNull();
  }

  /// <summary>
  /// Test that a DbContext with default key (no args) uses empty string as key.
  /// Default key matches perspectives with no [WhizbangPerspective] attribute.
  /// </summary>
  [Test]
  public async Task Generator_WithDefaultKey_UsesEmptyStringKeyAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]  // No args = default key ""
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should generate code with keys: [""]
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    await Assert.That(sourceText).Contains("DbContext keys: [\"\"]");
  }

  /// <summary>
  /// Test that a DbContext with single key is correctly discovered.
  /// Single-key DbContext matches perspectives with that key.
  /// </summary>
  [Test]
  public async Task Generator_WithSingleKey_DiscoversDbContextWithKeyAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      // Perspective with matching key
      [WhizbangPerspective("catalog")]
      public class TestPerspective {
        private readonly IPerspectiveStore<TestModel> _store;
        public TestPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task Update(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
      }

      [WhizbangDbContext("catalog")]
      public class CatalogDbContext : DbContext {
        public CatalogDbContext(DbContextOptions<CatalogDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should generate code with keys: ["catalog"]
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("CatalogDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    await Assert.That(sourceText).Contains("DbContext keys: [\"catalog\"]");
  }

  /// <summary>
  /// Test that a DbContext with multiple keys is correctly discovered.
  /// Multi-key DbContext matches perspectives with ANY matching key.
  /// </summary>
  [Test]
  public async Task Generator_WithMultipleKeys_DiscoversDbContextWithAllKeysAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      // Perspective with matching key (matches "catalog" key)
      [WhizbangPerspective("catalog")]
      public class TestPerspective {
        private readonly IPerspectiveStore<TestModel> _store;
        public TestPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task Update(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
      }

      [WhizbangDbContext("catalog", "products")]
      public class CatalogDbContext : DbContext {
        public CatalogDbContext(DbContextOptions<CatalogDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should generate code with keys: ["catalog", "products"]
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("CatalogDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    await Assert.That(sourceText).Contains("DbContext keys: [\"catalog\", \"products\"]");
  }

  #endregion

  #region Generated Code Structure Tests

  /// <summary>
  /// Test that generator produces DbContext partial class with correct structure.
  /// Partial class should contain DbSet properties for discovered perspectives.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesPartialClassAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should have correct namespace
    await Assert.That(sourceText).Contains("namespace TestApp");

    // Should be partial class
    await Assert.That(sourceText).Contains("public partial class TestDbContext");

    // Should have auto-generated header
    await Assert.That(sourceText).Contains("// <auto-generated/>");
  }

  /// <summary>
  /// Test that generator produces registration metadata file.
  /// Registration metadata enables runtime model registration.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesRegistrationMetadataAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Should have GeneratedModelRegistration class
    await Assert.That(sourceText).Contains("public static class GeneratedModelRegistration");

    // Should have Initialize method
    await Assert.That(sourceText).Contains("public static void Initialize()");

    // Should have ModuleInitializer attribute
    await Assert.That(sourceText).Contains("[ModuleInitializer]");
  }

  /// <summary>
  /// Regression lock: EVERY generated AddDbContext registration must wire UseWhizbangFunctions() (the
  /// JsonbSet etc. translators the collective-apply ExecuteUpdate depends on). The generator emits the
  /// registration twice — the public AddDbContext method AND GeneratedModelRegistration.Initialize's
  /// RemoveAll+re-add — and the second one previously omitted UseWhizbangFunctions. Since
  /// ReassertGeneratedModelRegistration re-runs the second path, the live DbContext lost the translator and
  /// collective-apply threw "could not be translated". Both paths now share one emission helper; this
  /// asserts no registration can drift again.
  /// </summary>
  [Test]
  public async Task Generator_EveryDbContextRegistration_WiresUseWhizbangFunctionsAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var sawRegistration = false;
    foreach (var generated in result.GeneratedSources) {
      var text = generated.SourceText.ToString();
      // Match real registrations only (services.AddDbContext<...>), not doc-comment mentions.
      var addCount = _addDbContextPattern().Count(text);
      if (addCount == 0) {
        continue;
      }
      sawRegistration = true;
      var useCount = _useWhizbangFunctionsPattern().Count(text);
      await Assert.That(useCount).IsGreaterThanOrEqualTo(addCount)
        .Because($"every AddDbContext registration in {generated.HintName} must call UseWhizbangFunctions() so the "
          + $"JsonbSet translator is wired for collective-apply ExecuteUpdate. Found {addCount} AddDbContext vs {useCount} UseWhizbangFunctions.");

      // The call won't compile without the Functions namespace imported (CS1061) — a real consumer build
      // catches it, but assert it here so the source generator can't ship an un-compilable registration.
      await Assert.That(text).Contains("Whizbang.Data.EFCore.Postgres.Functions")
        .Because($"{generated.HintName} calls UseWhizbangFunctions() so it must import Whizbang.Data.EFCore.Postgres.Functions.");
    }

    await Assert.That(sawRegistration).IsTrue()
      .Because("the generator should emit at least one AddDbContext registration for a [WhizbangDbContext] type.");
  }

  /// <summary>
  /// Test that generator produces schema extensions file.
  /// Schema extensions provide EnsureWhizbangTablesCreatedAsync method.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesSchemaExtensionsAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Should have extension class
    await Assert.That(sourceText).Contains("public static class");
    await Assert.That(sourceText).Contains("SchemaExtensions");

    // Should have EnsureWhizbangDatabaseInitializedAsync method
    await Assert.That(sourceText).Contains("EnsureWhizbangDatabaseInitializedAsync");
  }

  /// <summary>
  /// Test that generator produces OnModelCreating override in DbContext partial class.
  /// The override should call ConfigureWhizbang() and then OnModelCreatingExtended().
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesOnModelCreatingOverrideAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should have OnModelCreating override
    await Assert.That(sourceText).Contains("protected override void OnModelCreating(ModelBuilder modelBuilder)");

    // Should call ConfigureWhizbang()
    await Assert.That(sourceText).Contains("modelBuilder.ConfigureWhizbang();");

    // Should call OnModelCreatingExtended()
    await Assert.That(sourceText).Contains("OnModelCreatingExtended(modelBuilder);");
  }

  /// <summary>
  /// Test that generator produces OnModelCreatingExtended partial method declaration.
  /// This provides the hook for users to add custom EF Core model configuration.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesOnModelCreatingExtendedHookAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should have partial method declaration
    await Assert.That(sourceText).Contains("partial void OnModelCreatingExtended(ModelBuilder modelBuilder);");
  }

  /// <summary>
  /// The generated context's OnConfiguring calls the base context's, then the consumer's hook, then gives the options what
  /// strongly-typed ids need when they lack the Whizbang options extension (#2518): last, so it sees a provider the hook
  /// sets. Its OnModelCreating hands the convention the context, which refuses options it could not reach.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_GeneratesOnConfiguringThatConfiguresAfterTheBaseAndTheHookAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var sourceText = result.GeneratedSources.Single(s => s.HintName.Contains("TestDbContext.Generated")).SourceText.ToString();
    var onConfiguring = sourceText.IndexOf("protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) {", StringComparison.Ordinal);
    var baseCall = sourceText.IndexOf("base.OnConfiguring(optionsBuilder);", StringComparison.Ordinal);
    var hook = sourceText.IndexOf("OnConfiguringExtended(optionsBuilder);", StringComparison.Ordinal);
    var configure = sourceText.IndexOf("WhizbangIdConvention.Configure(optionsBuilder);", StringComparison.Ordinal);
    await Assert.That(onConfiguring).IsGreaterThan(0);
    await Assert.That(baseCall).IsGreaterThan(onConfiguring);
    await Assert.That(hook).IsGreaterThan(baseCall);
    await Assert.That(configure).IsGreaterThan(hook);
    await Assert.That(sourceText).Contains("partial void OnConfiguringExtended(DbContextOptionsBuilder optionsBuilder);");
    await Assert.That(sourceText).Contains("WhizbangIdConvention.Apply(modelBuilder, this);");
  }

  /// <summary>
  /// Every generated context gives each protected perspective model member the protected reader, last in OnModelCreating
  /// so it sees each member's stored type after the temporal and id conventions (#2918).
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_AppliesTheProtectedDocumentMembersLastInOnModelCreatingAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var sourceText = result.GeneratedSources.Single(s => s.HintName.Contains("TestDbContext.Generated")).SourceText.ToString();
    var ids = sourceText.IndexOf("WhizbangIdConvention.Apply(modelBuilder, this);", StringComparison.Ordinal);
    var temporal = sourceText.IndexOf("CanonicalTemporalConvention.Apply(modelBuilder);", StringComparison.Ordinal);
    var protectedMembers = sourceText.IndexOf("Perspectives.ProtectedDocumentMembers.Apply(modelBuilder);", StringComparison.Ordinal);
    var jsonMembers = sourceText.IndexOf("Perspectives.JsonElementMemberConvention.Apply(modelBuilder);", StringComparison.Ordinal);
    await Assert.That(temporal).IsGreaterThan(0);
    await Assert.That(jsonMembers).IsGreaterThan(sourceText.IndexOf("OnModelCreatingExtended(modelBuilder);", StringComparison.Ordinal))
      .Because("the walk has to see what the consumer configured (#3210)");
    await Assert.That(protectedMembers).IsGreaterThan(jsonMembers)
      .Because("a protected member keeps the protected reader");
    await Assert.That(ids).IsGreaterThan(temporal);
    await Assert.That(protectedMembers).IsGreaterThan(ids);
  }

  /// <summary>
  /// A context that overrides OnConfiguring itself gets WHIZ711 at its override, naming the hook, and no second override
  /// from the generator (#2518).
  /// </summary>
  [Test]
  public async Task Generator_WithDbContextThatOverridesOnConfiguring_ReportsWhiz711Async() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var whiz711 = result.Diagnostics.Where(d => d.Id == "WHIZ711").ToList();
    var sourceText = result.GeneratedSources.Single(s => s.HintName.Contains("TestDbContext.Generated")).SourceText.ToString();
    await Assert.That(whiz711).Count().IsEqualTo(1);
    await Assert.That(whiz711[0].Severity).IsEqualTo(Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    await Assert.That(whiz711[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("OnConfiguringExtended");
    await Assert.That(whiz711[0].Location.SourceTree).IsNotNull().Because("it points at the consumer's override");
    await Assert.That(sourceText).DoesNotContain("void OnConfiguring(");
  }

  /// <summary>
  /// Only an override of Entity Framework's <c>OnConfiguring(DbContextOptionsBuilder)</c> is the consumer's own: a method
  /// that only shares its name, one that overrides nothing or one that overrides an overload with another parameter list,
  /// gets no WHIZ711, and the generated context still overrides <c>OnConfiguring</c> (#2518).
  /// </summary>
  [Test]
  [Arguments("public void OnConfiguring(string reason) { }", "")]
  [Arguments(
    "protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder, int attempt) { }",
    "public abstract class AttemptingContext : DbContext {\n  protected AttemptingContext(DbContextOptions options) : base(options) { }\n  protected virtual void OnConfiguring(DbContextOptionsBuilder optionsBuilder, int attempt) { }\n}")]
  public async Task Generator_WithAnOnConfiguringThatIsNotEntityFrameworksOverride_ReportsNoWhiz711Async(
      string member, string baseContext) {
    var baseType = baseContext.Length == 0 ? "DbContext" : "AttemptingContext";
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      {{baseContext}}

      [WhizbangDbContext]
      public partial class TestDbContext : {{baseType}} {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

        {{member}}
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var sourceText = result.GeneratedSources.Single(s => s.HintName.Contains("TestDbContext.Generated")).SourceText.ToString();
    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ711")).IsEmpty();
    await Assert.That(sourceText).Contains("protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) {");
  }

  /// <summary>
  /// Test that generated code includes required using directives.
  /// Must include Whizbang.Data.EFCore.Postgres.Generated for ConfigureWhizbang() extension.
  /// </summary>
  [Test]
  public async Task Generator_WithDiscoveredDbContext_IncludesRequiredUsingDirectivesAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should include required using directives (now with global:: prefix for consistency)
    await Assert.That(sourceText).Contains("using Microsoft.EntityFrameworkCore;");
    await Assert.That(sourceText).Contains("using global::Whizbang.Core.Lenses;");
    await Assert.That(sourceText).Contains("using global::Whizbang.Data.EFCore.Postgres.Generated;");
  }

  /// <summary>
  /// Test that OnModelCreating includes XML documentation explaining the pattern.
  /// Documentation helps users understand the hook system.
  /// </summary>
  [Test]
  public async Task Generator_OnModelCreating_IncludesXmlDocumentationAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should have XML summary for OnModelCreating
    await Assert.That(sourceText).Contains("/// <summary>");
    await Assert.That(sourceText).Contains("/// Configures the EF Core model for this DbContext.");
    await Assert.That(sourceText).Contains("/// Calls modelBuilder.ConfigureWhizbang() for auto-generated configurations,");
    await Assert.That(sourceText).Contains("/// then calls OnModelCreatingExtended() for custom user configurations.");

    // Should have XML summary for OnModelCreatingExtended
    await Assert.That(sourceText).Contains("/// Override this method to extend the model configuration beyond Whizbang's auto-generated setup.");
    await Assert.That(sourceText).Contains("/// Use this for custom entity configurations, indexes, constraints, etc.");
  }

  /// <summary>
  /// Test that multiple DbContexts each get their own OnModelCreating override.
  /// Each DbContext partial class should have independent configuration.
  /// </summary>
  [Test]
  public async Task Generator_WithMultipleDbContexts_GeneratesOnModelCreatingForEachAsync() {
    // Arrange
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      // Perspective for catalog key
      [WhizbangPerspective("catalog")]
      public class CatalogPerspective {
        private readonly IPerspectiveStore<TestModel> _store;
        public CatalogPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task Update(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
      }

      // Perspective for orders key
      [WhizbangPerspective("orders")]
      public class OrdersPerspective {
        private readonly IPerspectiveStore<TestModel> _store;
        public OrdersPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task Update(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
      }

      [WhizbangDbContext("catalog")]
      public partial class CatalogDbContext : DbContext {
        public CatalogDbContext(DbContextOptions<CatalogDbContext> options) : base(options) { }
      }

      [WhizbangDbContext("orders")]
      public partial class OrdersDbContext : DbContext {
        public OrdersDbContext(DbContextOptions<OrdersDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var catalogPartial = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("CatalogDbContext.Generated"));
    await Assert.That(catalogPartial).IsNotNull();

    var ordersPartial = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("OrdersDbContext.Generated"));
    await Assert.That(ordersPartial).IsNotNull();

    // Both should have OnModelCreating override
    var catalogSource = catalogPartial!.SourceText.ToString();
    await Assert.That(catalogSource).Contains("protected override void OnModelCreating(ModelBuilder modelBuilder)");
    await Assert.That(catalogSource).Contains("modelBuilder.ConfigureWhizbang();");

    var ordersSource = ordersPartial!.SourceText.ToString();
    await Assert.That(ordersSource).Contains("protected override void OnModelCreating(ModelBuilder modelBuilder)");
    await Assert.That(ordersSource).Contains("modelBuilder.ConfigureWhizbang();");
  }

  #endregion

  #region AOT Schema Generation Tests

  /// <summary>
  /// Test that schema extensions include core infrastructure schema SQL via migrations.
  /// All core tables are now created via numbered migration files embedded as tuples.
  /// Checks for a subset of key tables to verify migrations are embedded correctly.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_IncludesCoreInfrastructureSchemaAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Should call ExecuteMigrationsAsync to execute all migrations
    await Assert.That(sourceText).Contains("await ExecuteMigrationsAsync(dbContext");

    // Should use runtime schema generation via PostgresSchemaBuilder (AOT-compatible)
    await Assert.That(sourceText).Contains("PostgresSchemaBuilder.Instance.BuildInfrastructureSchema");
    await Assert.That(sourceText).Contains("ExecuteCoreInfrastructureTablesAsync");

    // Should configure schema with correct prefix
    await Assert.That(sourceText).Contains("InfrastructurePrefix: \"wh_\"");
    await Assert.That(sourceText).Contains("PerspectivePrefix: \"wh_per_\"");
  }

  /// <summary>
  /// Test that event_store table includes stream_id and scope columns.
  /// These columns are required for migration compatibility.
  /// </summary>
  [Test]
  public async Task Generator_EventStoreTable_IncludesStreamIdAndScopeColumnsAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Should use runtime schema generation (schema structure defined in PostgresSchemaBuilder, not in template)
    await Assert.That(sourceText).Contains("PostgresSchemaBuilder.Instance.BuildInfrastructureSchema");

    // Should have ExecuteCoreInfrastructureTablesAsync method that creates tables
    await Assert.That(sourceText).Contains("ExecuteCoreInfrastructureTablesAsync");

    // Schema configuration is passed at runtime
    await Assert.That(sourceText).Contains("SchemaConfiguration");
  }

  /// <summary>
  /// Test that migration SQL uses proper escaping for ExecuteSqlRawAsync.
  /// Migration SQL stored in tuples should use verbatim strings (@"...")
  /// and be called via ExecuteSqlRawAsync for each migration.
  /// </summary>
  [Test]
  public async Task Generator_SchemaSQL_UsesPropperEscapingForExecuteSqlRawAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Migration SQL is carried in tuples as verbatim UTF-8 literals decoded at run time (#1622), once for the
    // assembly in the shared migration set (#2388).
    // Pattern: ("migration_name.sql", global::System.Text.Encoding.UTF8.GetString(@"SQL content"u8))
    var migrationScripts = result.GeneratedSources.Single(s => s.HintName == "WhizbangMigrationScripts.g.cs").SourceText.ToString();
    await Assert.That(migrationScripts).Contains(".sql\", global::System.Text.Encoding.UTF8.GetString(@\"");

    // Should call ExecuteSqlRawAsync with migration SQL (variable names may vary: sql, transformedSql, etc.)
    await Assert.That(sourceText).Contains("await dbContext.Database.ExecuteSqlRawAsync(");
  }

  /// <summary>
  /// Test that perspective_cursors table has composite primary key.
  /// The PK should be (stream_id, perspective_name).
  /// </summary>
  [Test]
  public async Task Generator_PerspectiveCursors_HasCompositePrimaryKeyAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Should use runtime schema generation (constraints defined in PostgresSchemaBuilder)
    await Assert.That(sourceText).Contains("PostgresSchemaBuilder.Instance.BuildInfrastructureSchema");

    // Should have ExecuteConstraintsAsync method for adding FKs and composite PKs
    await Assert.That(sourceText).Contains("ExecuteConstraintsAsync");
  }

  /// <summary>
  /// Test that schema extensions call ExecuteMigrationsAsync.
  /// Migrations enhance the core schema with additional features.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_RetryPathClearsStaleTransactionEnlistmentAsync() {
    // A transient failure can leave a dead transaction enlisted on the context (rollback over a
    // broken connection is best-effort). The retry path MUST clear it before the next attempt, or
    // EF's retrying execution strategy refuses to start (OnFirstExecution) and a transient outage
    // becomes a permanent init failure — a never-ready pod.
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    var retryIdx = sourceText.IndexOf("Reset state for retry", StringComparison.Ordinal);
    await Assert.That(retryIdx).IsGreaterThan(0);
    var clearIdx = sourceText.IndexOf("Database.CurrentTransaction is not null", StringComparison.Ordinal);
    await Assert.That(clearIdx).IsGreaterThan(0)
      .Because("the retry path checks for a stale enlistment left by the failed attempt");
    await Assert.That(clearIdx).IsLessThan(retryIdx)
      .Because("the stale enlistment clears BEFORE the next attempt's state reset");
    await Assert.That(sourceText.Substring(clearIdx, Math.Min(400, sourceText.Length - clearIdx)))
      .Contains("UseTransactionAsync(null")
      .Because("clearing = detaching the dead transaction from the context");
  }

  [Test]
  public async Task Generator_SchemaExtensions_CallsExecuteMigrationsAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Should have ExecuteMigrationsAsync method
    await Assert.That(sourceText).Contains("ExecuteMigrationsAsync");

    // Should call it from EnsureWhizbangDatabaseInitializedAsync
    await Assert.That(sourceText).Contains("await ExecuteMigrationsAsync(dbContext");
  }

  [Test]
  public async Task Generator_SchemaExtensions_UsesXactLockWithTransactionAndRetryAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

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

    // Each step runs in a transaction of its own under the transaction-level advisory lock (PgBouncer-safe), which the
    // step runner takes (pg_try_advisory_xact_lock; SchemaStepRunnerTests pins it). Nothing session-level is generated.
    await Assert.That(sourceText).Contains("Whizbang.Data.EFCore.Postgres.SchemaStepRunner(");
    await Assert.That(sourceText).DoesNotContain("SELECT pg_try_advisory_lock(");
    await Assert.That(sourceText).DoesNotContain("pg_advisory_unlock");

    // Should have fast path with bulk hash comparison
    await Assert.That(sourceText).Contains("_bulkGetHashesAsync");
    await Assert.That(sourceText).Contains("_compareHashes");

    // Should have outer retry loop with _isRetryableError
    await Assert.That(sourceText).Contains("_isRetryableError");

    // The DDL command timeout is resolved for the pass (SchemaCommandTimeout: 600s unless the init settings say
    // otherwise; SchemaCommandTimeoutTests pins the default). This used to look for "600" anywhere in the file, which
    // only the embedded migration text satisfied.
    await Assert.That(sourceText).Contains("Whizbang.Data.Postgres.SchemaCommandTimeout.Resolve(");

    // Should have owner column for migration categorization
    await Assert.That(sourceText).Contains("owner");

    // Should reference SchemaInitializationLog for structured logging
    await Assert.That(sourceText).Contains("SchemaInitializationLog");

    // Should accept initConnectionString parameter
    await Assert.That(sourceText).Contains("initConnectionString");
  }

  [Test]
  public async Task Generator_InitCallback_ResolvesInitConnectionStringAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Should try the name-init connection string first, the convention-based PgBouncer bypass, through the one
    // resolver's schema-initialization role (#2917).
    await Assert.That(sourceText).Contains("-init");
    await Assert.That(sourceText).Contains("SchemaInitConnection.FromConfiguration(config, initConnectionStringKey, null, logger)");

    // Should resolve IConfiguration from the service provider
    await Assert.That(sourceText).Contains("IConfiguration");

    // Should handle null config gracefully (GetService, not GetRequiredService)
    await Assert.That(sourceText).Contains("GetService<Microsoft.Extensions.Configuration.IConfiguration>");

    // Should pass initConnStr to EnsureWhizbangDatabaseInitializedAsync
    await Assert.That(sourceText).Contains("EnsureWhizbangDatabaseInitializedAsync");
  }

  /// <summary>
  /// A context the host does not register is skipped before the <c>-init</c> connection is read, as the path without
  /// one skips it: every context of a loaded assembly registers an initializer, and the host initializes its own.
  /// </summary>
  [Test]
  public async Task Generator_InitializationCallback_SkipsAContextTheHostDoesNotRegister_BeforeTheInitConnectionAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var sourceText = result.GeneratedSources.First(s => s.HintName.Contains("EFCoreModelRegistration")).SourceText.ToString();

    var check = sourceText.IndexOf("!isService.IsService(typeof(global::TestApp.TestDbContext))", StringComparison.Ordinal);
    await Assert.That(check).IsGreaterThan(-1);
    await Assert.That(check).IsLessThan(sourceText.IndexOf("if (initConnStr != null)", StringComparison.Ordinal))
      .Because("an unregistered context must be skipped before its -init connection builds a context for it");
  }

  #endregion

  #region No Generators Diagnostic Tests

  /// <summary>
  /// Test that generator reports no errors when DbContext is discovered.
  /// Successful discovery should not produce any diagnostics.
  /// </summary>
  [Test]
  public async Task Generator_WithValidDbContext_ProducesNoDiagnosticsAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should have no errors
    var errors = result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    await Assert.That(errors).IsEmpty();
  }

  /// <summary>
  /// Test that schema extensions include GIN indexes for the data and scope documents, and none for
  /// metadata unless a model declares it matches on metadata.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_IncludesGinIndexesForJsonbColumnsAsync() {
    // Arrange - use explicit perspective that implements IPerspectiveFor<TModel>
    // The PERSPECTIVE_BOILERPLATE doesn't implement the interface, so we need a full definition
    const string source = """
      using System.Threading;
      using System.Threading.Tasks;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      // Perspective that implements IPerspectiveFor<TModel> (required for generator discovery)
      public class TestPerspective : IPerspectiveFor<TestModel> {
        private readonly IPerspectiveStore<TestModel> _store;
        public TestPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task UpdateAsync(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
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

    // A model that declares nothing keeps only the scope document index. The data and metadata ones
    // are built only when [PerspectiveQueries] turns on matching on any field or on metadata. See
    // PerspectiveDocumentIndexGenerationTests for each declaration.
    // GIN indexes use "USING gin (column)" syntax
    await Assert.That(sourceText).DoesNotContain("USING gin (data)");
    await Assert.That(sourceText).DoesNotContain("USING gin (metadata)");
    await Assert.That(sourceText).Contains("USING gin (scope)");

    // Should have index names following convention
    await Assert.That(sourceText).DoesNotContain("_data_gin");
    await Assert.That(sourceText).DoesNotContain("_metadata_gin");
    await Assert.That(sourceText).Contains("_scope_gin");
  }

  [Test]
  public async Task Generator_SchemaExtensions_IncludesBtreeExpressionIndexForTenantScopeAsync() {
    // §7: a gin(scope) index cannot serve `scope->>'t' = ?` btree equality — the tenant filter that both
    // tenant-scoped lens queries AND every collective apply AND onto their WHERE. Without a btree EXPRESSION
    // index over `((scope->>'t'))` those queries seq-scan the whole perspective table (a production hazard
    // the apply-time index ensurer used to paper over). The schema generator must emit it at STARTUP so index
    // creation never happens in a live apply path.
    const string source = """
      using System.Threading;
      using System.Threading.Tasks;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      public class TestPerspective : IPerspectiveFor<TestModel> {
        private readonly IPerspectiveStore<TestModel> _store;
        public TestPerspective(IPerspectiveStore<TestModel> store) => _store = store;
        public Task UpdateAsync(TestEvent @event, CancellationToken ct = default) => Task.CompletedTask;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    await Assert.That(sourceText).Contains("(scope->>'t')")
      .Because("A btree EXPRESSION index over scope->>'t' is what makes the planner index-scan the tenant " +
        "filter (collective apply + lens) instead of seq-scanning; gin(scope) cannot serve ->> equality.");
    await Assert.That(sourceText).Contains("_scope_tenant")
      .Because("The tenant scope expression index follows the idx_<table>_scope_tenant naming convention.");
  }

  /// <summary>
  /// Test that perspective DDL includes physical fields marked with [PhysicalField] attribute.
  /// Physical fields should be added as separate columns in the CREATE TABLE statement.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_IncludesPhysicalFieldsInDDLAsync() {
    // Arrange - Model with [PhysicalField] attributes
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record EmbeddingModel {
        [StreamId]
        public Guid Id { get; init; }

        [PhysicalField]
        [Indexed]
        public Guid? ActivityId { get; init; }

        [PhysicalField]
        [Indexed]
        public string? ActivityTreeId { get; init; }

        public string Name { get; init; } = "";
      }

      public class EmbeddingPerspective : IPerspectiveFor<EmbeddingModel, TestEvent> {
        public EmbeddingModel Apply(EmbeddingModel currentData, TestEvent @event) {
          return currentData;
        }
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

    // Should include physical fields as columns in CREATE TABLE
    await Assert.That(sourceText).Contains("\"\"activity_id\"\" UUID")
      .Because("Physical field ActivityId should be in DDL as activity_id UUID column");
    await Assert.That(sourceText).Contains("\"\"activity_tree_id\"\" TEXT")
      .Because("Physical field ActivityTreeId should be in DDL as activity_tree_id TEXT column");

    // Should include indexes for physical fields marked with Indexed = true
    await Assert.That(sourceText).Contains("_activity_id")
      .Because("Physical field with Indexed=true should have an index");
    await Assert.That(sourceText).Contains("_activity_tree_id")
      .Because("Physical field with Indexed=true should have an index");
  }

  /// <summary>
  /// Test that physical fields using C# keyword type aliases (string, int, bool, etc.)
  /// map to the correct PostgreSQL column types instead of falling through to TEXT.
  /// Roslyn's FullyQualifiedFormat with UseSpecialTypes outputs keyword aliases for
  /// predefined types, so the type mapper must handle both forms.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_MapsKeywordTypeAliasesToCorrectPostgresTypesAsync() {
    // Arrange - Model with physical fields using types that Roslyn outputs as keyword aliases
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record TypeMappingModel {
        [StreamId]
        public Guid Id { get; init; }

        [PhysicalField]
        public int Count { get; init; }

        [PhysicalField]
        public long BigCount { get; init; }

        [PhysicalField]
        public short SmallCount { get; init; }

        [PhysicalField]
        public bool IsActive { get; init; }

        [PhysicalField]
        public string Label { get; init; } = "";

        [PhysicalField]
        public decimal Price { get; init; }

        [PhysicalField]
        public double Score { get; init; }

        [PhysicalField]
        public float Rating { get; init; }
      }

      public class TypeMappingPerspective : IPerspectiveFor<TypeMappingModel, TestEvent> {
        public TypeMappingModel Apply(TypeMappingModel currentData, TestEvent @event) {
          return currentData;
        }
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

    // Each keyword alias type must map to its correct PostgreSQL type, NOT fall through to TEXT
    await Assert.That(sourceText).Contains("\"\"count\"\" INTEGER")
      .Because("int should map to INTEGER, not TEXT");
    await Assert.That(sourceText).Contains("\"\"big_count\"\" BIGINT")
      .Because("long should map to BIGINT, not TEXT");
    await Assert.That(sourceText).Contains("\"\"small_count\"\" SMALLINT")
      .Because("short should map to SMALLINT, not TEXT");
    await Assert.That(sourceText).Contains("\"\"is_active\"\" BOOLEAN")
      .Because("bool should map to BOOLEAN, not TEXT");
    await Assert.That(sourceText).Contains("\"\"label\"\" TEXT")
      .Because("string should map to TEXT");
    await Assert.That(sourceText).Contains("\"\"price\"\" NUMERIC")
      .Because("decimal should map to NUMERIC, not TEXT");
    await Assert.That(sourceText).Contains("\"\"score\"\" DOUBLE PRECISION")
      .Because("double should map to DOUBLE PRECISION, not TEXT");
    await Assert.That(sourceText).Contains("\"\"rating\"\" REAL")
      .Because("float should map to REAL, not TEXT");
  }

  /// <summary>
  /// Test that physical fields using fully-qualified .NET type names (System.Guid, System.DateTime, etc.)
  /// continue to map correctly. These are non-keyword types that Roslyn outputs with the global:: prefix.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_MapsFullyQualifiedTypesToCorrectPostgresTypesAsync() {
    // Arrange - Model with physical fields using types that Roslyn outputs as global::System.X
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record DateTimeModel {
        [StreamId]
        public Guid Id { get; init; }

        [PhysicalField]
        public Guid CorrelationId { get; init; }

        [PhysicalField]
        public DateTime CreatedAt { get; init; }

        [PhysicalField]
        public DateTimeOffset UpdatedAt { get; init; }

        [PhysicalField]
        public DateOnly BirthDate { get; init; }

        [PhysicalField]
        public TimeOnly StartTime { get; init; }
      }

      public class DateTimePerspective : IPerspectiveFor<DateTimeModel, TestEvent> {
        public DateTimeModel Apply(DateTimeModel currentData, TestEvent @event) {
          return currentData;
        }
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

    await Assert.That(sourceText).Contains("\"\"correlation_id\"\" UUID")
      .Because("Guid should map to UUID");
    await Assert.That(sourceText).Contains("created_at TIMESTAMPTZ")
      .Because("DateTime should map to TIMESTAMPTZ");
    await Assert.That(sourceText).Contains("updated_at TIMESTAMPTZ")
      .Because("DateTimeOffset should map to TIMESTAMPTZ");
    await Assert.That(sourceText).Contains("\"\"birth_date\"\" DATE")
      .Because("DateOnly should map to DATE");
    await Assert.That(sourceText).Contains("\"\"start_time\"\" TIME")
      .Because("TimeOnly should map to TIME");
  }

  /// <summary>
  /// Test that physical fields using explicit global:: qualified types map correctly.
  /// Users may write global::System.Guid or global::System.DateTime directly in their models.
  /// The generator strips the global:: prefix before mapping, so these should work identically.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_MapsGlobalQualifiedTypesToCorrectPostgresTypesAsync() {
    // Arrange - Model with explicit global:: qualified type names
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record GlobalQualifiedModel {
        [StreamId]
        public global::System.Guid Id { get; init; }

        [PhysicalField]
        public global::System.Guid CorrelationId { get; init; }

        [PhysicalField]
        public global::System.DateTime CreatedAt { get; init; }

        [PhysicalField]
        public global::System.Boolean IsActive { get; init; }

        [PhysicalField]
        public global::System.Int32 Count { get; init; }
      }

      public class GlobalQualifiedPerspective : IPerspectiveFor<GlobalQualifiedModel, TestEvent> {
        public GlobalQualifiedModel Apply(GlobalQualifiedModel currentData, TestEvent @event) {
          return currentData;
        }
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

    await Assert.That(sourceText).Contains("\"\"correlation_id\"\" UUID")
      .Because("global::System.Guid should map to UUID");
    await Assert.That(sourceText).Contains("created_at TIMESTAMPTZ")
      .Because("global::System.DateTime should map to TIMESTAMPTZ");
    await Assert.That(sourceText).Contains("\"\"is_active\"\" BOOLEAN")
      .Because("global::System.Boolean should map to BOOLEAN");
    await Assert.That(sourceText).Contains("\"\"count\"\" INTEGER")
      .Because("global::System.Int32 should map to INTEGER");
  }

  /// <summary>
  /// Test that nullable physical fields with keyword type aliases map correctly.
  /// The nullable suffix (?) is stripped before type mapping, so int? should map the same as int.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_MapsNullableKeywordTypesToCorrectPostgresTypesAsync() {
    // Arrange - Model with nullable keyword-aliased types
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record NullableModel {
        [StreamId]
        public Guid Id { get; init; }

        [PhysicalField]
        public int? Count { get; init; }

        [PhysicalField]
        public bool? IsActive { get; init; }

        [PhysicalField]
        public long? BigCount { get; init; }

        [PhysicalField]
        public decimal? Price { get; init; }

        [PhysicalField]
        public DateTime? CreatedAt { get; init; }
      }

      public class NullablePerspective : IPerspectiveFor<NullableModel, TestEvent> {
        public NullableModel Apply(NullableModel currentData, TestEvent @event) {
          return currentData;
        }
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

    await Assert.That(sourceText).Contains("\"\"count\"\" INTEGER")
      .Because("int? should map to INTEGER after stripping nullable suffix");
    await Assert.That(sourceText).Contains("\"\"is_active\"\" BOOLEAN")
      .Because("bool? should map to BOOLEAN after stripping nullable suffix");
    await Assert.That(sourceText).Contains("\"\"big_count\"\" BIGINT")
      .Because("long? should map to BIGINT after stripping nullable suffix");
    await Assert.That(sourceText).Contains("\"\"price\"\" NUMERIC")
      .Because("decimal? should map to NUMERIC after stripping nullable suffix");
    await Assert.That(sourceText).Contains("created_at TIMESTAMPTZ")
      .Because("DateTime? should map to TIMESTAMPTZ after stripping nullable suffix");
  }

  /// <summary>
  /// Regression lock: EVERY generated DbContext configuration must carry the full npgsqlOptions, not
  /// just the ones registered through <c>AddDbContext</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// There are three places a context is configured: the public Add method, the model-registration
  /// re-add, and the schema initializer's dedicated context built from the initialization connection
  /// string. The first two share an emission helper and the third did not, so it was missing the EF
  /// vector mapping, the Whizbang function translators, and retry.
  /// </para>
  /// <para>
  /// The cost of that omission was not a compile error. The dedicated context is only built when an
  /// initialization connection string exists, so the path lay dormant until one was configured, and
  /// then EF model validation refused the vector property and no schema could be initialized at all.
  /// </para>
  /// <para>
  /// Asserted by counting rather than by looking at the helper, because the previous lock counted
  /// <c>services.AddDbContext&lt;</c> and the third path does not use it: a test shaped around one
  /// registration style cannot see a new one. Every <c>UseNpgsql</c> gets the same configuration or
  /// this fails.
  /// </para>
  /// </remarks>
  [Test]
  public async Task Generator_EveryDbContextConfiguration_CarriesTheFullNpgsqlOptionsAsync() {
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record EmbeddingModel {
        [StreamId]
        public Guid Id { get; init; }

        [VectorField(1536)]
        [Indexed]
        public float[]? Embeddings { get; init; }

        public string Name { get; init; } = "";
      }

      public class EmbeddingPerspective : IPerspectiveFor<EmbeddingModel, TestEvent> {
        public EmbeddingModel Apply(EmbeddingModel currentData, TestEvent @event) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var configurations = 0;
    var functions = 0;
    var retries = 0;
    var vectorMappings = 0;

    foreach (var generated in result.GeneratedSources) {
      foreach (var raw in generated.SourceText.ToString().Split('\n')) {
        var line = raw.Trim();
        // Comments mention these by name, and a mention is not a call.
        if (line.StartsWith("//", StringComparison.Ordinal)) {
          continue;
        }

        if (line.Contains(".UseNpgsql(", StringComparison.Ordinal)) { configurations++; }
        if (line.Contains("npgsqlOptions.UseWhizbangFunctions()", StringComparison.Ordinal)) { functions++; }
        if (line.Contains("npgsqlOptions.ExecutionStrategy(dependencies => new global::Whizbang.Data.EFCore.Postgres.WhizbangRetryingExecutionStrategy(dependencies))", StringComparison.Ordinal)) { retries++; }
        if (line.Contains("npgsqlOptions.UseVector()", StringComparison.Ordinal)) { vectorMappings++; }
      }
    }

    await Assert.That(configurations).IsGreaterThan(1)
      .Because("there is more than one place a context is configured, and this only means something "
        + "if it sees all of them");
    await Assert.That(functions).IsEqualTo(configurations)
      .Because("collective-apply ExecuteUpdate cannot translate JsonbSet without the translators");
    await Assert.That(retries).IsEqualTo(configurations)
      .Because("a context without the framework's strategy fails on the first transient error, a read-only pooled session's "
        + "25006 (#3019) among them, or retries for a caller that canceled (#3271)");
    await Assert.That(vectorMappings).IsEqualTo(configurations)
      .Because("the data-source handler is not the EF mapping: without npgsqlOptions.UseVector() the "
        + "model refuses a vector property and nothing can be initialized");
  }

  /// <summary>
  /// Test that perspective DDL includes vector fields marked with [VectorField] attribute.
  /// Vector fields should use pgvector's vector type with specified dimensions.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_IncludesVectorFieldsInDDLAsync() {
    // Arrange - Model with [VectorField] attribute
    const string source = """
      using System;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;

      [PerspectiveStorage(FieldStorageMode.Split)]
      public record EmbeddingModel {
        [StreamId]
        public Guid Id { get; init; }

        [VectorField(1536)]
        [Indexed]
        public float[]? Embeddings { get; init; }

        public string Name { get; init; } = "";
      }

      public class EmbeddingPerspective : IPerspectiveFor<EmbeddingModel, TestEvent> {
        public EmbeddingModel Apply(EmbeddingModel currentData, TestEvent @event) {
          return currentData;
        }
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

    // Should include vector field with dimensions
    await Assert.That(sourceText).Contains("vector(1536)")
      .Because("Vector field should be in DDL with correct dimensions");

    // Should include vector index with ivfflat method
    await Assert.That(sourceText).Contains("ivfflat")
      .Because("Vector field should have ivfflat index");
  }

  #endregion

  #region Nested Model Class Tests

  /// <summary>
  /// Test that perspectives with nested Model classes generate unique DbSet property names.
  /// Nested Model classes like "ActiveJobTemplate.Model" and "TaskItem.Model" should generate
  /// "ActiveJobTemplateModels" and "TaskItemModels", not duplicate "Models".
  /// This is the fix for CS0102: duplicate DbSet property names.
  /// </summary>
  [Test]
  public async Task Generator_WithNestedModelClasses_GeneratesUniqueDbSetNamesAsync() {
    // Arrange - Two perspectives with nested Model classes (the bug scenario)
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using System.Threading;
      using System.Threading.Tasks;

      namespace TestApp;

      // First nested Model pattern
      public static class ActiveJobTemplate {
        public record Model {
          public string Id { get; init; } = "";
          public string Name { get; init; } = "";
        }
      }

      // Second nested Model pattern
      public static class TaskItem {
        public record Model {
          public string Id { get; init; } = "";
          public string Description { get; init; } = "";
        }
      }

      // Event for perspectives
      public record JobEvent : IEvent;

      // Perspective for ActiveJobTemplate.Model
      public class ActiveJobTemplatePerspective : IPerspectiveFor<ActiveJobTemplate.Model> {
        private readonly IPerspectiveStore<ActiveJobTemplate.Model> _store;
        public ActiveJobTemplatePerspective(IPerspectiveStore<ActiveJobTemplate.Model> store) => _store = store;
        public string StreamId { get; } = "job";
        public Task ApplyAsync(MessageEnvelope<JobEvent> envelope, CancellationToken ct) => Task.CompletedTask;
      }

      // Perspective for TaskItem.Model
      public class TaskItemPerspective : IPerspectiveFor<TaskItem.Model> {
        private readonly IPerspectiveStore<TaskItem.Model> _store;
        public TaskItemPerspective(IPerspectiveStore<TaskItem.Model> store) => _store = store;
        public string StreamId { get; } = "task";
        public Task ApplyAsync(MessageEnvelope<JobEvent> envelope, CancellationToken ct) => Task.CompletedTask;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var partialClass = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();

    // Should have UNIQUE DbSet property names for nested Model classes
    // Bug fix: "Model" should become "ActiveJobTemplateModels" and "TaskItemModels"
    // not just "Models" for both (which causes CS0102 duplicate error)
    await Assert.That(sourceText).Contains("ActiveJobTemplateModels");
    await Assert.That(sourceText).Contains("TaskItemModels");

    // Should NOT have duplicate "Models" property
    // Count occurrences of " Models " (with spaces to avoid false positives)
    var modelsCount = sourceText.Split("public DbSet").Length - 1;
    await Assert.That(modelsCount).IsEqualTo(2); // Two unique DbSet properties
  }

  /// <summary>
  /// A declared column type reaches the DDL.
  /// </summary>
  /// <remarks>
  /// <para>
  /// This generator emits the table; the configuration generator emits the model. They derive the
  /// column type separately, so both have to honour what the author declared, or the model and the
  /// table describe different columns.
  /// </para>
  /// <para>
  /// A declared LENGTH reaches the table too, but as a constraint rather than as the column's type.
  /// In PostgreSQL a length-limited type is a constraint and nothing else, storage and performance
  /// being identical, and this generator emits CREATE TABLE and additive ADD COLUMN and never ALTER
  /// COLUMN TYPE. Emitting the limited type would therefore constrain a new database while an
  /// established one stayed unconstrained; a check constraint is additive and reaches both.
  /// </para>
  /// </remarks>
  [Test]
  public async Task Generator_DeclaredColumnType_AndDeclaredLength_BothReachTheTableAsync() {
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using System;

      namespace TestApp;

      public record LineageEvent : IEvent;

      public class LineageModel {
        [PhysicalField(ColumnType = "uuid[]")]
        public Guid[] AncestorIds { get; init; } = [];

        [PhysicalField(MaxLength = 64)]
        public string Label { get; init; } = "";
      }

      public class LineagePerspective : IPerspectiveFor<LineageModel, LineageEvent> {
        public LineageModel Apply(LineageModel currentData, LineageEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions", StringComparison.Ordinal));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    await Assert.That(sourceText).Contains("uuid[]", StringComparison.Ordinal)
      .Because("the derivation's fallback is text, so a declared type that did not win here would "
             + "create the array column as a delimited string.");

    // Named down to the column, because the framework's own migration tracking carries a
    // content_hash VARCHAR(64) and a looser assertion matches that instead of the column under test.
    await Assert.That(sourceText).Contains("\"\"label\"\" TEXT", StringComparison.Ordinal)
      .Because("the column keeps the type the length does not change; in PostgreSQL a limited type "
             + "is a constraint and nothing else.");
    await Assert.That(sourceText).DoesNotContain("\"\"label\"\" VARCHAR", StringComparison.OrdinalIgnoreCase)
      .Because("emitting the limited type would constrain a new database while an established one "
             + "stayed unconstrained, since the table is only ever created or added to.");

    await Assert.That(sourceText).Contains("CHECK (length(\"\"label\"\") <= 64) NOT VALID", StringComparison.Ordinal)
      .Because("the declared length is enforced from now on, on tables that already exist as well "
             + "as new ones, without scanning what is already there.");
    await Assert.That(sourceText).Contains("FROM pg_constraint WHERE conname = 'ck_wh_per_lineage_label_len'", StringComparison.Ordinal)
      .Because("PostgreSQL has no ADD CONSTRAINT IF NOT EXISTS and this script runs on every start, "
             + "so re-running it has to be silent.");
  }

  /// <summary>
  /// A constraint name too long for PostgreSQL is folded, and a column whose type the author named
  /// is left unconstrained.
  /// </summary>
  /// <remarks>
  /// <para>
  /// PostgreSQL truncates an identifier over 63 bytes rather than refusing it, so two constraints
  /// whose names differ only past that point would silently become the same one, and the guard that
  /// looks the constraint up by name before adding it would find the wrong one. The tail is replaced
  /// with a digest of the whole name instead, which has to come out the same on every start or the
  /// guard stops recognizing what the last start wrote and the statement fails on the second run.
  /// </para>
  /// <para>
  /// A length is a constraint on text. An author who named the column's type owns it, so a length
  /// beside it is not second-guessed with a constraint of the framework's own.
  /// </para>
  /// </remarks>
  [Test]
  public async Task Generator_ALengthConstraintName_IsFoldedToWhatPostgresStoresAsync() {
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record FoldingEvent : IEvent;

      public class FoldingModel {
        [PhysicalField(MaxLength = 64)]
        public string AnExtraordinarilyDescriptivePropertyNameThatNoIdentifierLimitWillHold { get; init; } = "";

        [PhysicalField(ColumnType = "citext", MaxLength = 64)]
        public string TypedLabel { get; init; } = "";
      }

      public class FoldingPerspective : IPerspectiveFor<FoldingModel, FoldingEvent> {
        public FoldingModel Apply(FoldingModel currentData, FoldingEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions", StringComparison.Ordinal));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    var names = sourceText.Split("conname = '", StringSplitOptions.None)
      .Skip(1)
      .Select(after => after[..after.IndexOf('\'', StringComparison.Ordinal)])
      .Where(name => name.StartsWith("ck_", StringComparison.Ordinal))
      .Distinct(StringComparer.Ordinal)
      .ToList();

    await Assert.That(names.Count).IsEqualTo(1)
      .Because("one of the two lengths is on a column whose type the author named, and that one is "
             + "the author's to constrain.");

    await Assert.That(names[0].Length).IsLessThanOrEqualTo(63)
      .Because("PostgreSQL truncates a longer identifier rather than refusing it, so two names that "
             + "differ only past the limit would silently become one.");

    await Assert.That(names[0][^9] == '_' && names[0][^8..].All(char.IsAsciiHexDigitLower)).IsTrue()
      .Because("the tail is a digest of the whole name, so the same name comes out on every start "
             + "and the guard recognizes what the last start wrote.");

    // Written twice: once where the table is created and once where a column is added to a table
    // that already exists. Both sites have to name the same constraint.
    await Assert.That(sourceText.Split(names[0], StringSplitOptions.None).Length - 1).IsGreaterThanOrEqualTo(2)
      .Because("the guard and the ALTER TABLE have to name the same constraint or the statement "
             + "adds one that is already there.");
  }

  /// <summary>
  /// A declared composite index, and a partial one, reach the DDL.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A composite covers properties filtered together, and its element order is the order declared,
  /// because that is what a composite index means: PostgreSQL answers a filter on a leading subset
  /// and cannot use the index for one that skips the leading property.
  /// </para>
  /// <para>
  /// The two elements here are deliberately of different storage. One is promoted to a column and
  /// one stays in the document, so the index mixes a column reference with an extraction -- which
  /// is what lets an author name a property without knowing which it is.
  /// </para>
  /// </remarks>
  [Test]
  public async Task Generator_DeclaredCompositeAndPartialIndexes_ReachTheTableAsync() {
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using System;

      namespace TestApp;

      public record DocEvent : IEvent;

      [PerspectiveIndex(nameof(TenantId), nameof(EntityType))]
      [PerspectiveIndex(nameof(TenantId), Where = "(data ->> 'Status') = 'active'")]
      public class DocModel {
        [PhysicalField]
        public Guid TenantId { get; init; }

        public string EntityType { get; init; } = "";
        public string Status { get; init; } = "";
      }

      public class DocPerspective : IPerspectiveFor<DocModel, DocEvent> {
        public DocModel Apply(DocModel currentData, DocEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions", StringComparison.Ordinal));
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    // The promoted property by its column, the document one by its extraction, in declared order.
    await Assert.That(sourceText).Contains("(\"\"tenant_id\"\", (data ->> 'EntityType'))", StringComparison.Ordinal)
      .Because("a composite mixes a column and an extraction, and keeps the declared order, since "
             + "the order is what decides which filters the index can answer.");

    await Assert.That(sourceText).Contains("WHERE (data ->> 'Status') = 'active'", StringComparison.Ordinal)
      .Because("the partial predicate is written through verbatim; it has to match the text of the "
             + "query's own filter or PostgreSQL will not use the index.");

    await Assert.That(sourceText).Contains("CREATE INDEX IF NOT EXISTS", StringComparison.Ordinal)
      .Because("the schema pass runs on every start, so every statement it emits is idempotent.");
  }

  /// <summary>
  /// Test that perspectives with nested Model classes generate correct table names.
  /// Nested Model classes should have table names that include the parent type.
  /// E.g., "wh_per_active_job_template" (Model suffix stripped) not just "wh_per_model"
  /// </summary>
  [Test]
  public async Task Generator_WithNestedModelClasses_GeneratesCorrectTableNamesAsync() {
    // Arrange - Same scenario as above
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using System.Threading;
      using System.Threading.Tasks;

      namespace TestApp;

      public static class ActiveJobTemplate {
        public record Model {
          public string Id { get; init; } = "";
        }
      }

      public record JobEvent : IEvent;

      public class ActiveJobTemplatePerspective : IPerspectiveFor<ActiveJobTemplate.Model> {
        private readonly IPerspectiveStore<ActiveJobTemplate.Model> _store;
        public ActiveJobTemplatePerspective(IPerspectiveStore<ActiveJobTemplate.Model> store) => _store = store;
        public string StreamId { get; } = "job";
        public Task ApplyAsync(MessageEnvelope<JobEvent> envelope, CancellationToken ct) => Task.CompletedTask;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var schemaExtensions = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));
    await Assert.That(schemaExtensions).IsNotNull();

    var sourceText = schemaExtensions!.SourceText.ToString();

    // Table name should include parent type (nested class scenario)
    // "ActiveJobTemplate.Model" → base name "active_job_template_model" → "Model" suffix stripped
    // → final table name: "wh_per_active_job_template"
    await Assert.That(sourceText).Contains("wh_per_active_job_template");

    // Should NOT have just "wh_per_model" (which would be the bug)
    // We can verify indirectly by ensuring the parent name is included
    await Assert.That(sourceText).Contains("active_job_template");
  }

  #endregion

  #region Nested Perspective Class Tests

  /// <summary>
  /// Test that perspectives nested inside static classes are discovered and registered.
  /// A consumer pattern: static class contains both Model and Projection classes.
  /// The Projection class implements IPerspectiveFor and should be discovered.
  /// </summary>
  /// <remarks>
  /// Bug report: Nested perspective classes like ActiveSessions.Projection were not being
  /// discovered, causing ILensQuery&lt;TModel&gt; to not be registered in DI.
  /// </remarks>
  [Test]
  public async Task Generator_WithNestedPerspectiveClass_DiscoversPerspectiveAsync() {
    // Arrange - consumer pattern: static class with nested Model and Projection
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      // Event type
      public record SessionStarted : IEvent;
      public record SessionEnded : IEvent;

      // consumer pattern: static class contains both Model and Projection
      public static class ActiveSessions {
        public class ActiveSessionsModel {
          public string Id { get; init; } = "";
          public string SessionName { get; init; } = "";
        }

        // Nested perspective class - THIS is the pattern that was failing
        public class Projection : IPerspectiveFor<ActiveSessionsModel, SessionStarted, SessionEnded> {
          public ActiveSessionsModel Apply(ActiveSessionsModel current, SessionStarted e) => current;
          public ActiveSessionsModel Apply(ActiveSessionsModel current, SessionEnded e) => current;
        }
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - The perspective should be discovered
    var diagnostics = result.Diagnostics
        .Where(d => d.Id == "EFCORE104" || d.Id == "EFCORE105")
        .ToList();

    // EFCORE104 reports count of discovered perspectives
    var countDiag = diagnostics.FirstOrDefault(d => d.Id == "EFCORE104");
    await Assert.That(countDiag).IsNotNull();
    await Assert.That(countDiag!.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("1 perspective");

    // EFCORE105 reports each discovered perspective
    var perspectiveDiag = diagnostics.FirstOrDefault(d => d.Id == "EFCORE105");
    await Assert.That(perspectiveDiag).IsNotNull();
    await Assert.That(perspectiveDiag!.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("ActiveSessions");
  }

  /// <summary>
  /// Test that nested perspective classes result in ILensQuery registration.
  /// The generated code should include registration for ILensQuery&lt;TModel&gt;.
  /// </summary>
  [Test]
  public async Task Generator_WithNestedPerspectiveClass_GeneratesLensQueryRegistrationAsync() {
    // Arrange - Same consumer pattern
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record ChatMessage : IEvent;

      public static class ActiveChatSummary {
        public class ActiveChatSummaryModel {
          public string Id { get; init; } = "";
          public int MessageCount { get; init; }
        }

        public class Projection : IPerspectiveFor<ActiveChatSummaryModel, ChatMessage> {
          public ActiveChatSummaryModel Apply(ActiveChatSummaryModel current, ChatMessage e) => current;
        }
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - Check that registration metadata is generated
    var registrationFile = result.GeneratedSources
        .FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registrationFile).IsNotNull();

    var sourceText = registrationFile!.SourceText.ToString();

    // Should register ILensQuery for the nested model
    await Assert.That(sourceText).Contains("ILensQuery<");
    await Assert.That(sourceText).Contains("ActiveChatSummaryModel");
  }

  /// <summary>
  /// Debug test: Output the full generated registration code for nested perspective classes.
  /// This helps verify that ILensQuery registration is properly generated.
  /// </summary>
  [Test]
  public async Task Generator_WithNestedPerspectiveClass_GeneratesCorrectRegistrationCodeAsync() {
    // Arrange - consumer pattern
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record SessionStarted : IEvent;

      public static class ActiveSessions {
        public class ActiveSessionsModel {
          public string Id { get; init; } = "";
        }

        public class Projection : IPerspectiveFor<ActiveSessionsModel, SessionStarted> {
          public ActiveSessionsModel Apply(ActiveSessionsModel current, SessionStarted e) => current;
        }
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - Check registration code
    var registrationFile = result.GeneratedSources
        .FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registrationFile).IsNotNull();

    var sourceText = registrationFile!.SourceText.ToString();

    // The registration code should include:
    // 1. ILensQuery<ActiveSessions.ActiveSessionsModel> registration
    // 2. IPerspectiveStore<ActiveSessions.ActiveSessionsModel> registration
    // 3. Table name includes containing type (wh_per_active_sessions_active_sessions_model)

    await Assert.That(sourceText).Contains("ILensQuery<global::TestApp.ActiveSessions.ActiveSessionsModel>");
    await Assert.That(sourceText).Contains("IPerspectiveStore<global::TestApp.ActiveSessions.ActiveSessionsModel>");
    // Nested model: ActiveSessions.ActiveSessionsModel -> table: wh_per_active_sessions_active_sessions_model
    await Assert.That(sourceText).Contains("wh_per_");
    await Assert.That(sourceText).Contains("active_sessions");
  }

  /// <summary>
  /// Test that multiple nested perspective classes in different static containers are all discovered.
  /// </summary>
  [Test]
  public async Task Generator_WithMultipleNestedPerspectiveClasses_DiscoversAllAsync() {
    // Arrange - Multiple static classes with nested perspectives
    const string source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record UserEvent : IEvent;
      public record OrderEvent : IEvent;

      public static class UserSessions {
        public class Model {
          public string Id { get; init; } = "";
        }
        public class Projection : IPerspectiveFor<Model, UserEvent> {
          public Model Apply(Model current, UserEvent e) => current;
        }
      }

      public static class OrderSummary {
        public class Model {
          public string Id { get; init; } = "";
        }
        public class Projection : IPerspectiveFor<Model, OrderEvent> {
          public Model Apply(Model current, OrderEvent e) => current;
        }
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - Both perspectives should be discovered
    var countDiag = result.Diagnostics.FirstOrDefault(d => d.Id == "EFCORE104");
    await Assert.That(countDiag).IsNotNull();
    await Assert.That(countDiag!.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("2 perspective");

    // DbContext partial should have DbSets for both
    var partialClass = result.GeneratedSources
        .FirstOrDefault(s => s.HintName.Contains("TestDbContext.Generated"));
    await Assert.That(partialClass).IsNotNull();

    var sourceText = partialClass!.SourceText.ToString();
    // Should have unique DbSet names based on containing type
    await Assert.That(sourceText).Contains("UserSessionsModels");
    await Assert.That(sourceText).Contains("OrderSummaryModels");
  }

  #endregion

  #region Step 5 - Register Perspective Associations Tests

  /// <summary>
  /// Test that schema extensions include Step 5 comment indicating perspective association registration.
  /// Step 5 registers perspective→event type mappings in wh_message_associations table.
  /// This enables _emit_event_store_chain to create perspective events.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_IncludesStep5_RegisterPerspectiveAssociationsAsync() {
    // Arrange - source with DbContext and a perspective
    const string source = """
      using System.Threading;
      using System.Threading.Tasks;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record TestModel { public string Id { get; init; } = ""; }

      public class TestPerspective : IPerspectiveFor<TestModel, TestEvent> {
        public TestModel Apply(TestModel current, TestEvent e) => current;
      }

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources
      .FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));

    // Assert - Step 5 should be present and call RegisterPerspectiveAssociationsAsync
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    // Should have Step 5 comment
    await Assert.That(sourceText).Contains("Step 5");

    // Should call RegisterPerspectiveAssociationsAsync
    await Assert.That(sourceText).Contains("RegisterPerspectiveAssociationsAsync");
  }

  /// <summary>
  /// Test that schema extensions contain all 5 initialization steps in order.
  /// Steps: 1) Core infrastructure, 2) Perspective tables, 3) Constraints, 4) Migrations, 5) Perspective associations.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_ContainsAllFiveStepsAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources
      .FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));

    // Assert - All 5 steps should be present
    await Assert.That(schemaExtensions).IsNotNull();
    var code = schemaExtensions!.SourceText.ToString();

    // Verify all steps exist
    await Assert.That(code).Contains("Step 1"); // Core infrastructure
    await Assert.That(code).Contains("Step 2"); // Perspective tables
    await Assert.That(code).Contains("Step 3"); // Constraints
    await Assert.That(code).Contains("Step 4"); // Migrations
    await Assert.That(code).Contains("Step 5"); // Perspective associations
  }

  /// <summary>
  /// Test that Step 5 calls RegisterPerspectiveAssociationsAsync with correct parameters.
  /// The generated code uses extension method pattern with schema and assembly name parameters.
  /// NOTE: The PERSPECTIVE_BOILERPLATE must include a perspective implementing IPerspectiveFor
  /// for this test to verify Step 5 generates the RegisterPerspectiveAssociationsAsync call.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_Step5UsesExtensionMethodPatternAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources
      .FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));

    // Assert - Should use extension method pattern
    await Assert.That(schemaExtensions).IsNotNull();
    var sourceText = schemaExtensions!.SourceText.ToString();

    // The generated code calls RegisterPerspectiveAssociationsAsync through its class, fully qualified, because the
    // associations are generated into <assembly name>.Generated and this file into <context namespace>.Generated
    // (#3105). This only happens when perspectives are detected and matched to the DbContext.
    await Assert.That(sourceText).Contains(
      "await global::TestAssembly.Generated.EFCorePerspectiveAssociationExtensions.RegisterPerspectiveAssociationsAsync(dbContext, ");
  }

  /// <summary>
  /// #2145: the associations step writes the collective event types this service handles, read from the consumer
  /// registry the host's service provider holds, and the schema currency check reads the same set, so a start whose
  /// handler set changed is not reported current and runs the step.
  /// </summary>
  [Test]
  public async Task Generator_HandledCollectiveSet_ReachesTheAssociationsStep_AndTheCurrencyCheckAsync() {
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources.First(s => s.HintName.Contains("SchemaExtensions")).SourceText.ToString();
    var registration = string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(schemaExtensions).Contains("logger, cancellationToken, _collectiveEventTypes.Value, _fanOutEventTypes.Value, _renamedTypes.Value);")
      .Because("the step passes the handled set, the fan-out set (#2619) and the renamed types the pass resolved, the sets its hash was computed over");
    await Assert.That(schemaExtensions.Split("SchemaCollectiveHandlers.ResolveRenamedTypes(dbContext, serviceProvider)").Length - 1).IsEqualTo(3)
      .Because("the pass, the currency check and the reported schema content must hash the same renamed types");
    await Assert.That(schemaExtensions).Contains("SchemaCollectiveHandlers.ResolveFanOutEventTypes(dbContext, serviceProvider)")
      .Because("the fan-out set is read from the host's fan-out registry for the pass and for the currency check");
    await Assert.That(registration).Contains("IsWhizbangSchemaCurrentAsync(ct, scope.ServiceProvider)")
      .Because("the currency check must hash the same handled set the pass would write");
  }

  /// <summary>
  /// Test that Step 5 is called AFTER Step 4 (migrations).
  /// The order matters because associations should only be registered after the
  /// wh_message_associations table and register_message_associations function are created.
  /// </summary>
  [Test]
  public async Task Generator_SchemaExtensions_Step5ComesAfterStep4Async() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public partial class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);
    var schemaExtensions = result.GeneratedSources
      .FirstOrDefault(s => s.HintName.Contains("SchemaExtensions"));

    // Assert - Step 5 must come after Step 4
    await Assert.That(schemaExtensions).IsNotNull();
    var code = schemaExtensions!.SourceText.ToString();

    // Find positions
    var step4Index = code.IndexOf("Step 4", StringComparison.Ordinal);
    var step5Index = code.IndexOf("Step 5", StringComparison.Ordinal);

    await Assert.That(step4Index).IsGreaterThan(-1);
    await Assert.That(step5Index).IsGreaterThan(-1);
    await Assert.That(step5Index).IsGreaterThan(step4Index);
  }

  #endregion

  #region Multi-Model ILensQuery Auto-Detection Tests

  // Multi-model boilerplate with two perspectives and a class injecting ILensQuery<T1, T2>
  private const string MULTI_LENS_BOILERPLATE = """
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Core.Lenses;

    // Events
    public record TestEvent : IEvent;
    public record TestEvent2 : IEvent;

    // Models
    public record ModelA {
      public string Id { get; init; } = "";
    }

    public record ModelB {
      public string Id { get; init; } = "";
    }

    public record ModelC {
      public string Id { get; init; } = "";
    }

    // Perspectives
    public class PerspectiveA : IPerspectiveFor<ModelA, TestEvent> {
      private readonly IPerspectiveStore<ModelA> _store;
      public PerspectiveA(IPerspectiveStore<ModelA> store) => _store = store;
      public ModelA Apply(ModelA currentData, TestEvent eventData) => currentData with { Id = "a" };
    }

    public class PerspectiveB : IPerspectiveFor<ModelB, TestEvent2> {
      private readonly IPerspectiveStore<ModelB> _store;
      public PerspectiveB(IPerspectiveStore<ModelB> store) => _store = store;
      public ModelB Apply(ModelB currentData, TestEvent2 eventData) => currentData with { Id = "b" };
    }

    public class PerspectiveC : IPerspectiveFor<ModelC, TestEvent> {
      private readonly IPerspectiveStore<ModelC> _store;
      public PerspectiveC(IPerspectiveStore<ModelC> store) => _store = store;
      public ModelC Apply(ModelC currentData, TestEvent eventData) => currentData with { Id = "c" };
    }
    """;

  /// <summary>
  /// Test that a constructor parameter typed as ILensQuery&lt;T1, T2&gt; is auto-detected
  /// and generates a transient registration in the registration metadata.
  /// </summary>
  [Test]
  public async Task Generator_WithMultiModelLensQueryConstructorParam_GeneratesRegistrationAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core.Lenses;

      namespace TestApp;

      {{MULTI_LENS_BOILERPLATE}}

      // Repository that uses multi-model ILensQuery
      public class MyRepository {
        public MyRepository(ILensQuery<ModelA, ModelB> query) { }
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Should generate transient registration for ILensQuery<ModelA, ModelB>
    await Assert.That(sourceText).Contains("services.AddTransient<Whizbang.Core.Lenses.ILensQuery<global::TestApp.ModelA, global::TestApp.ModelB>>");
    await Assert.That(sourceText).Contains("EFCorePostgresLensQuery<global::TestApp.ModelA, global::TestApp.ModelB>");

    // Should include table name mappings for both models
    await Assert.That(sourceText).Contains("[typeof(global::TestApp.ModelA)] = \"wh_per_model_a__store\"");
    await Assert.That(sourceText).Contains("[typeof(global::TestApp.ModelB)] = \"wh_per_model_b__store\"");

    // Should pass scopeContextAccessor and whizbangOptions to constructor
    // (constructor requires 4 params: context, tableNames, scopeContextAccessor, whizbangOptions)
    await Assert.That(sourceText).Contains("scopeContextAccessor")
      .Because("Multi-model LensQuery constructor requires IScopeContextAccessor parameter");
    await Assert.That(sourceText).Contains("whizbangOptions")
      .Because("Multi-model LensQuery constructor requires IOptions<WhizbangCoreOptions> parameter");

    // Should have auto-detected comment
    await Assert.That(sourceText).Contains("Auto-detected: ILensQuery<TestApp.ModelA, TestApp.ModelB>");
  }

  /// <summary>
  /// Test that when a model type in ILensQuery&lt;T1, T2&gt; has no corresponding perspective,
  /// WHIZ401 warning is reported and no registration is generated.
  /// </summary>
  [Test]
  public async Task Generator_WithMultiModelLensQuery_UnknownModel_ReportsWHIZ401Async() {
    // Arrange - UnknownModel has no perspective
    var source = """
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;
      using Whizbang.Core.Lenses;

      namespace TestApp;

      public record TestEvent : IEvent;
      public record ModelA { public string Id { get; init; } = ""; }
      public record UnknownModel { public string Id { get; init; } = ""; }

      public class PerspectiveA : IPerspectiveFor<ModelA, TestEvent> {
        private readonly IPerspectiveStore<ModelA> _store;
        public PerspectiveA(IPerspectiveStore<ModelA> store) => _store = store;
        public ModelA Apply(ModelA currentData, TestEvent eventData) => currentData with { Id = "a" };
      }

      // No perspective for UnknownModel!

      public class MyRepository {
        public MyRepository(ILensQuery<ModelA, UnknownModel> query) { }
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert - should report WHIZ401 warning
    var whiz401 = result.Diagnostics.FirstOrDefault(d => d.Id == "WHIZ401");
    await Assert.That(whiz401).IsNotNull();
    await Assert.That(whiz401!.Severity).IsEqualTo(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);

    // Should NOT generate registration for the invalid combo
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
    var sourceText = registration!.SourceText.ToString();
    await Assert.That(sourceText).DoesNotContain("ILensQuery<global::TestApp.ModelA, global::TestApp.UnknownModel>");
  }

  /// <summary>
  /// Test that when two different classes inject the same ILensQuery&lt;T1, T2&gt;,
  /// only one registration is generated (deduplication).
  /// </summary>
  [Test]
  public async Task Generator_WithMultiModelLensQuery_DuplicateUsage_RegistersOnceAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core.Lenses;

      namespace TestApp;

      {{MULTI_LENS_BOILERPLATE}}

      // Two different classes both inject ILensQuery<ModelA, ModelB>
      public class RepositoryOne {
        public RepositoryOne(ILensQuery<ModelA, ModelB> query) { }
      }

      public class RepositoryTwo {
        public RepositoryTwo(ILensQuery<ModelA, ModelB> query) { }
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Should contain ILensQuery<ModelA, ModelB> registration
    await Assert.That(sourceText).Contains("ILensQuery<global::TestApp.ModelA, global::TestApp.ModelB>");

    // Count occurrences - should appear exactly once as a registration target
    const string needle = "services.AddTransient<Whizbang.Core.Lenses.ILensQuery<global::TestApp.ModelA, global::TestApp.ModelB>>";
    var registrationCount = 0;
    var searchIndex = 0;
    while ((searchIndex = sourceText.IndexOf(needle, searchIndex, StringComparison.Ordinal)) != -1) {
      registrationCount++;
      searchIndex += needle.Length;
    }
    await Assert.That(registrationCount).IsEqualTo(1);
  }

  /// <summary>
  /// Test that ILensQuery&lt;T1, T2, T3&gt; (arity 3) is auto-detected and generates registration.
  /// </summary>
  [Test]
  public async Task Generator_WithMultiModelLensQuery_ThreeModels_GeneratesRegistrationAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core.Lenses;

      namespace TestApp;

      {{MULTI_LENS_BOILERPLATE}}

      // Repository that uses three-model ILensQuery
      public class TripleRepository {
        public TripleRepository(ILensQuery<ModelA, ModelB, ModelC> query) { }
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Should generate registration for three-model ILensQuery
    await Assert.That(sourceText).Contains("ILensQuery<global::TestApp.ModelA, global::TestApp.ModelB, global::TestApp.ModelC>");
    await Assert.That(sourceText).Contains("EFCorePostgresLensQuery<global::TestApp.ModelA, global::TestApp.ModelB, global::TestApp.ModelC>");

    // Should pass scopeContextAccessor and whizbangOptions to constructor
    await Assert.That(sourceText).Contains("scopeContextAccessor")
      .Because("Multi-model LensQuery constructor requires IScopeContextAccessor parameter");
    await Assert.That(sourceText).Contains("whizbangOptions")
      .Because("Multi-model LensQuery constructor requires IOptions<WhizbangCoreOptions> parameter");

    // Should include all three table name mappings
    await Assert.That(sourceText).Contains("[typeof(global::TestApp.ModelA)] = \"wh_per_model_a__store\"");
    await Assert.That(sourceText).Contains("[typeof(global::TestApp.ModelB)] = \"wh_per_model_b__store\"");
    await Assert.That(sourceText).Contains("[typeof(global::TestApp.ModelC)] = \"wh_per_model_c__store\"");
  }

  /// <summary>
  /// Test that auto-detected multi-model ILensQuery generates correct table names
  /// matching the wh_per_ + snake_case convention used by perspectives.
  /// </summary>
  [Test]
  public async Task Generator_WithMultiModelLensQuery_GeneratesCorrectTableNamesAsync() {
    // Arrange
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core.Lenses;

      namespace TestApp;

      {{MULTI_LENS_BOILERPLATE}}

      public class MyRepo {
        public MyRepo(ILensQuery<ModelA, ModelB> query) { }
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();

    var sourceText = registration!.SourceText.ToString();

    // Table names should use wh_per_ prefix with snake_case model names
    // These should match what the perspective pipeline generates
    await Assert.That(sourceText).Contains("\"wh_per_model_a__store\"");
    await Assert.That(sourceText).Contains("\"wh_per_model_b__store\"");

    // The table names in multi-model registration should be in a Dictionary
    await Assert.That(sourceText).Contains("global::System.Collections.Generic.Dictionary<global::System.Type, string>");
  }

  #endregion

  #region PerspectiveDataCoalescer registration — WORKAROUND(dotnet/efcore#38625)
  // upstream-workaround: dotnet/efcore#38625

  // EF Core 10's ComplexProperty().ToJson() materializes a JSON-absent complex collection as null (the CLR
  // `= []` initializer is ignored), so rows written before a nested collection property was added are
  // poison-on-touch. The generator emits a PerspectiveDataCoalescer registration per perspective model that
  // restores every non-nullable List<T>/array in the Data graph (and PerspectiveScope.Extensions) to empty.
  // These tests pin that emission; remove them with the workaround once a fixed EF Core release ships.

  [Test]
  public async Task Generator_ModelWithNestedCollections_EmitsRecursiveDataCoalescerRegistrationAsync() {
    // Arrange - a model two complex-collection levels deep, with a nullable collection that must be skipped.
    const string source = """
      #nullable enable
      using System;
      using System.Collections.Generic;
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;
      using Whizbang.Core;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      public record NestedEvent : IEvent;

      public class ItemEntry {
        public string Label { get; set; } = "";
        public List<Guid> TagIds { get; set; } = [];
        public List<Guid>? OptionalIds { get; set; }
      }

      public class GroupEntry {
        public string Title { get; set; } = "";
        public List<ItemEntry> Items { get; set; } = [];
      }

      public class NestedModel {
        public string Name { get; set; } = "";
        public List<GroupEntry> Groups { get; set; } = [];
      }

      public class NestedPerspective : IPerspectiveFor<NestedModel, NestedEvent> {
        public NestedModel Apply(NestedModel currentData, NestedEvent eventData) => currentData;
      }

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
    var sourceText = registration!.SourceText.ToString();

    // The registration is emitted, marked with the upstream-issue token for future removal.
    await Assert.That(sourceText).Contains("PerspectiveDataCoalescer.Register(typeof(global::Whizbang.Core.Lenses.PerspectiveRow<global::TestApp.NestedModel>)");
    await Assert.That(sourceText).Contains("WORKAROUND(dotnet/efcore#38625)");

    // The framework's Scope.Extensions is always coalesced (it null-materializes on complex-mode rows too).
    await Assert.That(sourceText).Contains("row.Scope.Extensions ??=");

    // The model graph is walked recursively: top-level, nested complex elements, and the deepest Guid list.
    await Assert.That(sourceText).Contains("data.Groups ??= new global::System.Collections.Generic.List<global::TestApp.GroupEntry>();");
    await Assert.That(sourceText).Contains(".Items ??= new global::System.Collections.Generic.List<global::TestApp.ItemEntry>();");
    await Assert.That(sourceText).Contains(".TagIds ??= new global::System.Collections.Generic.List<global::System.Guid>();");

    // Nullable-annotated collections are a legitimate null — never coalesced.
    await Assert.That(sourceText).DoesNotContain("OptionalIds ??=");
  }

  [Test]
  public async Task Generator_ModelWithoutCollections_EmitsScopeOnlyCoalescerRegistrationAsync() {
    // Arrange - the flat boilerplate model (string Id only): no data-graph statements, but the registration
    // still exists for the framework-level Scope.Extensions coalesce.
    var source = $$"""
      using Microsoft.EntityFrameworkCore;
      using Whizbang.Data.EFCore.Custom;

      namespace TestApp;

      {{PERSPECTIVE_BOILERPLATE}}

      [WhizbangDbContext]
      public class TestDbContext : DbContext {
        public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
      }
      """;

    // Act
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    // Assert
    var registration = result.GeneratedSources.FirstOrDefault(s => s.HintName.Contains("EFCoreModelRegistration"));
    await Assert.That(registration).IsNotNull();
    var sourceText = registration!.SourceText.ToString();

    await Assert.That(sourceText).Contains("PerspectiveDataCoalescer.Register(typeof(global::Whizbang.Core.Lenses.PerspectiveRow<global::TestApp.TestModel>)");
    await Assert.That(sourceText).Contains("row.Scope.Extensions ??=");
    // A model with no coalescible collections gets no data-graph walk.
    await Assert.That(sourceText).DoesNotContain("var data = row.Data;");
  }

  #endregion
}
