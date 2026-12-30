// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Data.EFCore.Postgres.Generators.Limits;
using Whizbang.Generators.Shared.Limits;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Data.EFCore.Postgres.Generators;

/// <summary>
/// Source generator that discovers Perspective implementations and generates EF Core ModelBuilder setup.
/// Generates a ConfigureWhizbang() extension method that configures:
/// - PerspectiveRow&lt;TModel&gt; entities (discovered from IPerspectiveFor&lt;TModel&gt; perspectives)
/// - InboxRecord, OutboxRecord, EventStoreRecord, ServiceInstanceRecord (fixed Whizbang entities)
/// Uses EF Core 10 ComplexProperty().ToJson() for JSONB columns (Postgres).
/// Table names are configurable via MSBuild properties:
/// - WhizbangStripTableNameSuffixes (default: true) - Strip common suffixes like Model, Projection, Dto
/// - WhizbangTableNameSuffixesToStrip (default: ReadModel,Model,Projection,Dto,View) - Suffixes to strip
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedCode_ImplementsIDiagnosticsInterfaceAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_HasCorrectGeneratorNameAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_ReportsCorrectPerspectiveCountAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:LogDiscoveryDiagnostics_OutputsPerspectiveDetailsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_WithNoPerspectives_ReportsZeroAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_DeduplicatesPerspectivesAsync</tests>
[Generator]
public class EFCorePerspectiveConfigurationGenerator : IIncrementalGenerator {
  /// <summary>
  /// Syntax predicate: admits a class with a base list, so it can implement the interfaces the transform looks for.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <summary>
  /// Syntax predicate: admits a class declaration with at least one attribute and a base list.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsAttributedClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { AttributeLists.Count: > 0, BaseList.Types.Count: > 0 };

  /// <summary>
  /// Initializes the incremental generator by discovering perspectives and registering source generation.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedCode_ImplementsIDiagnosticsInterfaceAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_HasCorrectGeneratorNameAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_ReportsCorrectPerspectiveCountAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:LogDiscoveryDiagnostics_OutputsPerspectiveDetailsAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_WithNoPerspectives_ReportsZeroAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_DeduplicatesPerspectivesAsync</tests>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Read table name configuration from MSBuild properties
    var tableNameConfig = context.AnalyzerConfigOptionsProvider.Select(
        ConfigurationUtilities.SelectTableNameConfig
    );

    // Read optional max identifier length override from MSBuild properties
    var maxIdLengthOverride = context.AnalyzerConfigOptionsProvider.Select(
        ConfigurationUtilities.SelectMaxIdentifierLengthOverride
    );

    // Discover classes implementing IPerspectiveFor<TModel>
    var perspectiveCandidates = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractPerspectiveCandidate(ctx, ct)
    ).Where(static info => info is not null);

    // Discover DbContexts with [WhizbangDbContext] attribute to extract schema
    var dbContextClasses = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsAttributedClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extractDbContextSchema(ctx, ct)
    ).Where(static schema => schema is not null);

    // Combine perspective candidates with table name configuration and max identifier length override
    var perspectivesWithConfig = perspectiveCandidates.Collect()
        .Combine(tableNameConfig)
        .Combine(maxIdLengthOverride);

    //  Combine with DbContext schema and compilation
    var allData = perspectivesWithConfig
        .Combine(dbContextClasses.Collect())
        .Combine(context.CompilationProvider);

    // Generate ModelBuilder extension method with all Whizbang entities
    context.RegisterSourceOutput(
        allData,
        static (ctx, data) => {
          var candidates = data.Left.Left.Left.Left;
          var config = data.Left.Left.Left.Right;
          var maxIdOverride = data.Left.Left.Right;
          var dbContextSchemas = data.Left.Right;
          var compilation = data.Right;

          // Skip generation if this IS the library project itself
          // The library should not have this class baked in - only consuming projects should
          if (compilation.AssemblyName == "Whizbang.Data.EFCore.Postgres") {
            return;
          }

          // Get provider limits - use override if configured, otherwise PostgreSQL defaults
          IDbProviderLimits limits = maxIdOverride.HasValue
              ? new OverriddenPostgresLimits(maxIdOverride.Value)
              : PostgresLimits.Instance;

          // Build PerspectiveInfo with table names using config
          var allPerspectives = candidates
              .Where(c => c is not null)
              .Select(c => _buildPerspectiveInfo(c!, config))
              .ToList();

          // Validate identifier lengths and report diagnostics
          var perspectives = _validatePerspectiveIdentifiers(ctx, allPerspectives, limits);

          // Extract schema from first DbContext (typically one per project)
          // If no DbContext found or no schema specified, defaults to null and generator will derive from namespace
          string? schema = dbContextSchemas.IsEmpty ? null : dbContextSchemas[0];

          _generateModelBuilderExtension(ctx, perspectives, schema);
        }
    );
  }

  /// <summary>
  /// Validates identifier lengths for all perspectives and reports diagnostics.
  /// Returns only perspectives that pass all validation checks.
  /// </summary>
  private static ImmutableArray<PerspectiveInfo> _validatePerspectiveIdentifiers(
      SourceProductionContext context,
      List<PerspectiveInfo> allPerspectives,
      IDbProviderLimits limits) {

    var valid = allPerspectives.Where(perspective => _validateSinglePerspective(context, perspective, limits)).ToList();
    foreach (var collision in PerspectiveTableNaming.Collisions(
        valid.Select(p => (p.TableName, p.ModelTypeName.Replace(GLOBAL_PREFIX, ""), p.ModelLocation)))) {
      context.ReportDiagnostic(collision);
    }
    return [.. valid];
  }

  /// <summary>
  /// Validates a single perspective's identifiers. Returns true if valid (no errors).
  /// </summary>
  private static bool _validateSinglePerspective(
      SourceProductionContext context,
      PerspectiveInfo perspective,
      IDbProviderLimits limits) {

    var hasError = false;

    // Validate table name: a manual one must be a valid perspective table name (WHIZ824), and any must fit (WHIZ820)
    if (perspective.IsManualTableName && !PerspectiveTableNaming.IsValidManualName(perspective.TableName)) {
      context.ReportDiagnostic(Diagnostic.Create(
          PerspectiveTableNaming.InvalidManualTableName,
          perspective.ModelLocation,
          perspective.ModelTypeName.Replace(GLOBAL_PREFIX, ""),
          perspective.TableName));
      hasError = true;
    } else if (IdentifierValidation.ValidateTableName(perspective.TableName, limits) is not null) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.TableNameExceedsLimit,
          perspective.ModelLocation,
          perspective.ModelTypeName,
          perspective.TableName,
          IdentifierValidation.GetByteCount(perspective.TableName),
          limits.ProviderName,
          limits.MaxTableNameBytes
      ));
      hasError = true;
    }

    // Validate physical field column and index names
    // S3267: Loop has side effects (reporting diagnostics) and must not short-circuit — LINQ not appropriate
#pragma warning disable S3267
    foreach (var field in perspective.PhysicalFields) {
      if (_validatePhysicalField(context, perspective, field, limits)) {
        hasError = true;
      }
    }
#pragma warning restore S3267

    return !hasError;
  }

  /// <summary>
  /// Validates a physical field's column and index names. Returns true if any error found.
  /// </summary>
  private static bool _validatePhysicalField(
      SourceProductionContext context,
      PerspectiveInfo perspective,
      PhysicalFieldInfo field,
      IDbProviderLimits limits) {

    var hasError = false;

    var columnError = IdentifierValidation.ValidateColumnName(field.ColumnName, limits);
    if (columnError is not null) {
      context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.ColumnNameExceedsLimit,
          perspective.ModelLocation,
          field.PropertyName,
          perspective.ModelTypeName,
          field.ColumnName,
          IdentifierValidation.GetByteCount(field.ColumnName),
          limits.ProviderName,
          limits.MaxColumnNameBytes
      ));
      hasError = true;
    }

    if (field.IsIndexed || field.IsUnique) {
      var indexName = $"ix_{perspective.TableName}_{field.ColumnName}";
      var indexError = IdentifierValidation.ValidateIndexName(indexName, limits);
      if (indexError is not null) {
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.IndexNameExceedsLimit,
            perspective.ModelLocation,
            indexName,
            field.PropertyName,
            perspective.ModelTypeName,
            IdentifierValidation.GetByteCount(indexName),
            limits.ProviderName,
            limits.MaxIndexNameBytes
        ));
        hasError = true;
      }
    }

    return hasError;
  }

  /// <summary>
  /// Helper class for overriding PostgreSQL limits via MSBuild property.
  /// </summary>
  private sealed class OverriddenPostgresLimits(int maxLength) : IDbProviderLimits {
    public int MaxTableNameBytes { get; } = maxLength;
    public int MaxColumnNameBytes { get; } = maxLength;
    public int MaxIndexNameBytes { get; } = maxLength;
    public string ProviderName { get; } = $"PostgreSQL (override: {maxLength})";
  }

  /// <summary>
  /// Extracts schema name from a DbContext class with [WhizbangDbContext] attribute.
  /// Returns the Schema property value if specified, otherwise derives from namespace.
  /// Returns null if the class doesn't have [WhizbangDbContext] attribute.
  /// </summary>
  private static string? _extractDbContextSchema(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
    var classDecl = (ClassDeclarationSyntax)context.Node;

    // Check if class inherits from DbContext. The bind guard shares that exit: a declaration Roslyn
    // bound no named type for has no base chain to walk, so it is not a DbContext either and the
    // symbol is never dereferenced.
    if (context.SemanticModel.GetDeclaredSymbol(classDecl, ct) is not INamedTypeSymbol symbol
        || !_inheritsFromDbContext(symbol)) {
      return null;
    }

    // Check for [WhizbangDbContext] attribute
    var attribute = symbol.GetAttributes()
        .FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, "Whizbang.Data.EFCore.Custom.WhizbangDbContextAttribute"));

    if (attribute is null) {
      return null;  // No attribute = not discovered
    }

    // Extract Schema property from attribute
    var schemaProp = attribute.NamedArguments
        .FirstOrDefault(kvp => kvp.Key == "Schema");

    if (schemaProp.Key == "Schema" && schemaProp.Value.Value is string schemaValue) {
      return schemaValue;
    }

    // No Schema property set, derive from namespace
    // Roslyn renders the global namespace as the literal "<global namespace>", which is never
    // empty (issue #707): ask the symbol, and let an empty string reach the default-schema arm.
    var namespaceName = TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(symbol));
    return _deriveSchemaFromNamespace(namespaceName);
  }


  /// <summary>True for any perspective interface, marker or event-carrying, that the candidate scan
  /// matches.</summary>
  private static bool _isPerspectiveInterface(INamedTypeSymbol iface) {
    var originalDef = TypeNameUtilities.Display(iface.OriginalDefinition);
    return originalDef == "Whizbang.Core.Perspectives.IPerspectiveFor<TModel>" ||
           originalDef == "Whizbang.Core.Perspectives.IPerspectiveWithActionsFor<TModel>" ||
           originalDef == "Whizbang.Core.Perspectives.IPerspectiveBase<TModel>" ||
           originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveFor<TModel,", StringComparison.Ordinal) ||
           originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveWithActionsFor<TModel,", StringComparison.Ordinal) ||
           originalDef.StartsWith("Whizbang.Core.Perspectives.IPerspectiveBase<TModel,", StringComparison.Ordinal);
  }

  /// <summary>True when <paramref name="symbol"/> has <c>Microsoft.EntityFrameworkCore.DbContext</c>
  /// somewhere in its base chain.</summary>
  private static bool _inheritsFromDbContext(INamedTypeSymbol symbol) {
    for (var baseType = symbol.BaseType; baseType != null; baseType = baseType.BaseType) {
      if (TypeNameUtilities.IsNamed(baseType, "Microsoft.EntityFrameworkCore.DbContext")) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Derives PostgreSQL schema name from namespace.
  /// Examples:
  /// - "ECommerce.InventoryWorker" → "inventory"
  /// - "ECommerce.BFF.API" → "bff"
  /// - "MyApp.OrderService" → "order"
  /// </summary>
  private static string _deriveSchemaFromNamespace(string namespaceName) {
    if (string.IsNullOrEmpty(namespaceName)) {
      return "public"; // Default PostgreSQL schema
    }

    // Split namespace into segments
    var segments = namespaceName.Split('.');

    // Take the last segment (e.g., "InventoryWorker", "API")
    var lastSegment = segments[^1];

    // If last segment is generic (API, Service, etc.), take second-to-last
    if ((lastSegment.Equals("API", StringComparison.OrdinalIgnoreCase) ||
         lastSegment.Equals("Service", StringComparison.OrdinalIgnoreCase) ||
         lastSegment.Equals("Worker", StringComparison.OrdinalIgnoreCase)) &&
        segments.Length > 1) {
      lastSegment = segments[^2];
    }

    // Remove common suffixes (case-insensitive), by a scan: a regular expression's match timeout is wall-clock time,
    // and losing it on a loaded build machine makes the generator emit nothing (#1942).
    lastSegment = NamingConventionUtilities.RemoveAllIgnoringCase(lastSegment, "Worker");
    lastSegment = NamingConventionUtilities.RemoveAllIgnoringCase(lastSegment, "Service");

    // Convert to lowercase
    return lastSegment.ToLowerInvariant();
  }

  /// <summary>
  /// Extracts perspective candidate information from a class implementing IPerspectiveFor.
  /// Discovers TModel type from IPerspectiveFor&lt;TModel&gt; base interface (first type argument).
  /// Returns null if the class doesn't implement the interface.
  /// Does not apply table name configuration - that happens in _buildPerspectiveInfo.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_ReportsCorrectPerspectiveCountAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:LogDiscoveryDiagnostics_OutputsPerspectiveDetailsAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_DeduplicatesPerspectivesAsync</tests>
  private static PerspectiveCandidate? _extractPerspectiveCandidate(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
    var classDecl = (ClassDeclarationSyntax)context.Node;

    // Check if class implements IPerspectiveFor<TModel> base interface or any variant.
    // IPerspectiveFor has multiple overloads:
    // - IPerspectiveFor<TModel> (base marker)
    // - IPerspectiveFor<TModel, TEvent1>
    // - IPerspectiveFor<TModel, TEvent1, TEvent2>
    // ... up to IPerspectiveFor<TModel, TEvent1, ..., TEvent5>
    // The bind guard shares this exit: a declaration Roslyn bound no named type for implements no
    // interfaces either, so it is not a perspective and the symbol is never dereferenced.
    if (context.SemanticModel.GetDeclaredSymbol(classDecl, ct) is not INamedTypeSymbol symbol
        || symbol.AllInterfaces.FirstOrDefault(_isPerspectiveInterface) is not { } perspectiveForInterface) {
      return null; // Unbound declaration, or not a perspective
    }

    // Perspective discovered - extract TModel from first type argument
    var modelType = perspectiveForInterface.TypeArguments[0];

    // Extract physical fields from model type. A keyed model's row-key parts are columns of its composite key (#3013).
    var keyParts = KeyedModelDiscovery.HasRowKeys(modelType) ? KeyedModelDiscovery.From(modelType).Parts : null;
    var physicalFields = _extractPhysicalFields(modelType as INamedTypeSymbol)
        .AddRange(keyParts is null ? [] : keyParts.Select(KeyedModelDiscovery.ToPhysicalField));

    // Detect polymorphic properties in model type
    var hasPolymorphicProperties = _hasPolymorphicProperties(modelType as INamedTypeSymbol);

    return new PerspectiveCandidate(
        ModelTypeName: TypeNameUtilities.FullyQualified(modelType),
        // The rule both drivers share (#1719): the model's [PerspectiveTable] name, or its generated base name.
        TableSource: PerspectiveTableNaming.From(modelType),
        PhysicalFields: physicalFields,
        HasPolymorphicProperties: hasPolymorphicProperties,
        PropertyAccessPaths: _propertyAccessPaths(modelType as INamedTypeSymbol),
        BuildsDataIndex: PerspectiveQueriesDiscovery.From(modelType as INamedTypeSymbol).BuildsDataIndex,
        ModelLocation: LocationUtilities.FirstOrNone(modelType),
        RowKeyColumns: keyParts is null ? null : [.. keyParts.Select(static p => p.ColumnName)]
    );
  }

  /// <summary>
  /// Builds the final PerspectiveInfo from a candidate by applying table name configuration.
  /// </summary>
  private static PerspectiveInfo _buildPerspectiveInfo(
      PerspectiveCandidate candidate,
      TableNameConfig config) {

    // The manual name as written, or the generated one under the build's suffix settings
    var tableName = candidate.TableSource.TableName(config);

    return new PerspectiveInfo(
        ModelTypeName: candidate.ModelTypeName,
        TableName: tableName,
        PhysicalFields: candidate.PhysicalFields,
        HasPolymorphicProperties: candidate.HasPolymorphicProperties,
        PropertyAccessPaths: candidate.PropertyAccessPaths,
        BuildsDataIndex: candidate.BuildsDataIndex,
        ModelLocation: candidate.ModelLocation,
        IsManualTableName: candidate.TableSource.IsManual,
        RowKeyColumns: candidate.RowKeyColumns);
  }

  // upstream-workaround: dotnet/efcore#40023
  /// <summary>
  /// The document's collections Entity Framework is to fill through their properties: each one with a setter it may
  /// call outside an object initializer, by member path (#3176, dotnet/efcore#40023).
  /// </summary>
  /// <remarks>Asked of the shared discovery, which WHIZ206 asks too, so the two cannot disagree about a member.</remarks>
  private static EquatableArray<string> _propertyAccessPaths(INamedTypeSymbol? modelType) =>
    [.. CollectionMemberDiscovery.From(modelType).Where(static c => c.HasSetter).Select(static c => c.Path)];

  /// <summary>
  /// The statement that has Entity Framework fill each of the document's collections with a setter through its
  /// property, or a comment when there is none.
  /// </summary>
  private static string _dataPropertyAccess(PerspectiveInfo perspective) =>
    perspective.PropertyAccessPaths.Count > 0
      ? "global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectivePropertyAccess.UseProperties(d, "
        + string.Join(", ", perspective.PropertyAccessPaths.Select(static p => $"\"{p}\"")) + ");"
      : "// No collection with a setter in the document.";

  private const string GLOBAL_PREFIX = "global::";
  private const string PHYSICAL_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.PhysicalFieldAttribute";
  private const string VECTOR_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.VectorFieldAttribute";
  private const string POLYMORPHIC_DISCRIMINATOR_ATTRIBUTE = "Whizbang.Core.Perspectives.PolymorphicDiscriminatorAttribute";

  /// <summary>
  /// Extracts physical field information from a model type.
  /// </summary>
  private static ImmutableArray<PhysicalFieldInfo> _extractPhysicalFields(INamedTypeSymbol? modelType) {
    if (modelType is null) {
      return [];
    }

    var physicalFields = new List<PhysicalFieldInfo>();
    var properties = modelType.GetMembers()
        .OfType<IPropertySymbol>()
        .Where(p => !p.IsStatic);

    foreach (var property in properties) {
      var physicalFieldAttr = property.GetAttributes()
          .FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, PHYSICAL_FIELD_ATTRIBUTE));

      var vectorFieldAttr = property.GetAttributes()
          .FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, VECTOR_FIELD_ATTRIBUTE));

      var polymorphicDiscriminatorAttr = property.GetAttributes()
          .FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, POLYMORPHIC_DISCRIMINATOR_ATTRIBUTE));

      if (physicalFieldAttr is not null) {
        var info = _extractPhysicalFieldInfo(property, physicalFieldAttr);
        if (info is not null) {
          physicalFields.Add(info);
        }
      } else if (vectorFieldAttr is not null) {
        var info = _extractVectorFieldInfo(property, vectorFieldAttr);
        if (info is not null) {
          physicalFields.Add(info);
        }
      } else if (polymorphicDiscriminatorAttr is not null) {
        var info = _extractPolymorphicDiscriminatorInfo(property, polymorphicDiscriminatorAttr);
        if (info is not null) {
          physicalFields.Add(info);
        }
      }
    }

    return [.. physicalFields];
  }

  /// <summary>
  /// Extracts PhysicalFieldInfo from a [PhysicalField] attribute.
  /// </summary>
  private static PhysicalFieldInfo? _extractPhysicalFieldInfo(IPropertySymbol property, AttributeData attribute) {
    var propertyName = property.Name;
    var typeName = TypeNameUtilities.FullyQualified(property.Type);

    // Extract named arguments
    bool isIndexed = JsonIndexDiscovery.DeclaredKind(property) is > 0;
    // [Indexed] is the universal way to ask for an index, so a promoted field uses the same attribute
    // a document field does: [PhysicalField] says promote, [Indexed] says index, and together they
    // say promote and index. PhysicalField's own Indexed flag still works for code written before
    // that, so either spelling is honored and neither turns the other off.

    bool isUnique = false;
    int? maxLength = null;
    string? columnName = null;
    string? columnType = null;

    foreach (var namedArg in attribute.NamedArguments) {
      switch (namedArg.Key) {
        case "Unique":
          isUnique = namedArg.Value.Value is true;
          break;
        case "MaxLength":
          // Handle various numeric types - -1 or 0 means "not set" (unlimited TEXT)
          if (namedArg.Value.Kind == TypedConstantKind.Primitive && namedArg.Value.Value != null) {
            var maxLengthVal = System.Convert.ToInt32(namedArg.Value.Value, CultureInfo.InvariantCulture);
            if (maxLengthVal > 0) {
              maxLength = maxLengthVal;
            }
          }
          break;
        case "ColumnName":
          columnName = namedArg.Value.Value as string;
          break;
        case "ColumnType":
          // Verbatim: the set of types a server might have is open, so there is nothing to
          // validate against that would not refuse the cases this exists for.
          columnType = namedArg.Value.Value as string;
          break;
      }
    }

    // The declared name, else the snake_case of the property, folded as PostgreSQL folds a bare name (#2686)
    var finalColumnName = PostgresIdentifiers.ColumnName(columnName, propertyName);

    return new PhysicalFieldInfo(
        PropertyName: propertyName,
        ColumnName: finalColumnName,
        TypeName: typeName,
        IsIndexed: isIndexed,
        IsUnique: isUnique,
        MaxLength: maxLength,
        IsVector: false,
        VectorDimensions: null,
        VectorDistanceMetric: null,
        VectorIndexType: null,
        VectorIndexLists: null,
        // An object, a collection or a dictionary is a jsonb column unless the author declared otherwise.
        ColumnType: columnType ?? PhysicalFieldScalar.DefaultColumnType(property.Type),
        EnumScalarType: PhysicalFieldScalar.EnumColumnScalar(property.Type),
        EnumMembers: PhysicalFieldScalar.EnumMembers(property.Type),
        EnumIsFlags: PhysicalFieldScalar.IsFlagsEnum(property.Type)
    );
  }

  /// <summary>
  /// Extracts PhysicalFieldInfo from a [VectorField] attribute.
  /// </summary>
  private static PhysicalFieldInfo? _extractVectorFieldInfo(IPropertySymbol property, AttributeData attribute) {
    var propertyName = property.Name;
    var typeName = TypeNameUtilities.FullyQualified(property.Type);

    // Extract constructor argument (dimensions)
    int? dimensions = null;
    if (attribute.ConstructorArguments.Length > 0) {
      dimensions = attribute.ConstructorArguments[0].Value as int?;
    }

    // Extract named arguments
    var distanceMetric = GeneratorVectorDistanceMetric.Cosine; // Default
    var indexType = GeneratorVectorIndexType.IVFFlat; // Default
    var isIndexed = JsonIndexDiscovery.DeclaredKind(property) is > 0; // [Indexed] is how a vector asks for its index, like any other field
    string? columnName = null;
    int? indexLists = null;

    foreach (var namedArg in attribute.NamedArguments) {
      switch (namedArg.Key) {
        case "DistanceMetric":
          if (namedArg.Value.Value is int metricValue) {
            distanceMetric = (GeneratorVectorDistanceMetric)metricValue;
          }
          break;
        case "IndexType":
          if (namedArg.Value.Value is int indexTypeValue) {
            indexType = (GeneratorVectorIndexType)indexTypeValue;
          }
          break;
        case "ColumnName":
          columnName = namedArg.Value.Value as string;
          break;
        case "IndexLists":
          indexLists = namedArg.Value.Value as int?;
          break;
      }
    }

    // The declared name, else the snake_case of the property, folded as PostgreSQL folds a bare name (#2686)
    var finalColumnName = PostgresIdentifiers.ColumnName(columnName, propertyName);

    // If not indexed, set index type to None
    if (!isIndexed) {
      indexType = GeneratorVectorIndexType.None;
    }

    return new PhysicalFieldInfo(
        PropertyName: propertyName,
        ColumnName: finalColumnName,
        TypeName: typeName,
        IsIndexed: isIndexed,
        IsUnique: false, // Vectors are never unique
        MaxLength: null, // N/A for vectors
        IsVector: true,
        VectorDimensions: dimensions,
        VectorDistanceMetric: distanceMetric,
        VectorIndexType: indexType,
        VectorIndexLists: indexLists,
        IsSharedVector: VectorFieldDiscovery.IsShared(attribute)
    );
  }

  /// <summary>
  /// Extracts PhysicalFieldInfo from a [PolymorphicDiscriminator] attribute.
  /// Polymorphic discriminators are always string columns with an index for efficient queries.
  /// </summary>
  private static PhysicalFieldInfo? _extractPolymorphicDiscriminatorInfo(
      IPropertySymbol property,
      AttributeData attribute) {
    var propertyName = property.Name;

    // Polymorphic discriminators are always strings (type name discriminator)
    const string typeName = "global::System.String";

    // Extract named arguments
    string? columnName = null;

    foreach (var namedArg in attribute.NamedArguments) {
      if (namedArg.Key == "ColumnName") {
        columnName = namedArg.Value.Value as string;
      }
    }

    // The declared name, else the snake_case of the property, folded as PostgreSQL folds a bare name (#2686)
    var finalColumnName = PostgresIdentifiers.ColumnName(columnName, propertyName);

    return new PhysicalFieldInfo(
        PropertyName: propertyName,
        ColumnName: finalColumnName,
        TypeName: typeName,
        IsIndexed: true, // Discriminators are always indexed for efficient queries
        IsUnique: false, // Discriminators are not unique (many rows can have same type)
        MaxLength: null, // No max length - TEXT type for full type names
        IsVector: false,
        VectorDimensions: null,
        VectorDistanceMetric: null,
        VectorIndexType: null,
        VectorIndexLists: null
    );
  }

  /// <summary>
  /// Whether the model has to be stored as one opaque value rather than as a mapped complex
  /// property.
  /// </summary>
  /// <remarks>
  /// Asked of the shared discovery, because the analyzer that warns about an index declared on such
  /// a model has to reach the same answer. Two copies of this question are two answers waiting to
  /// disagree, and the disagreement would be silent: a model would be told its index is unservable
  /// while the generator emitted it, or the reverse.
  /// </remarks>
  private static bool _hasPolymorphicProperties(INamedTypeSymbol? modelType) =>
      MappedPathDiscovery.MustStoreOpaquely(modelType);

  /// <summary>
  /// Generates EF Core shadow property configurations for physical fields.
  /// </summary>
  private static string _generatePhysicalFieldConfigurations(
      ImmutableArray<PhysicalFieldInfo> physicalFields,
      string tableName,
      bool keepsLives) {
    if (physicalFields.IsEmpty) {
      return string.Empty;
    }

    var sb = new StringBuilder();

    foreach (var field in physicalFields) {
      // Generate shadow property configuration
      var columnType = _getEFCoreColumnType(field);

      sb.AppendLine($"      // Physical field: {field.PropertyName}");
      sb.AppendLine($"      entity.Property<{_getCSharpType(field)}>(\"{field.ColumnName}\")");
      sb.AppendLine($"        .HasColumnName(\"{field.ColumnName}\")");
      if (_isJsonbColumn(field)) {
        // Read and written as one value under the persistence profile, the options the atomic upsert
        // writes the column with. Left to the data source, a date inside it would be read under the
        // default profile, which expects a rendering rather than the canonical number.
        sb.AppendLine($"        .HasColumnType(\"{columnType}\")");
        sb.AppendLine($"        .HasConversion({COLUMN_CONVERTER}<{_getCSharpType(field)}>());");
      } else if (field.IdScalarType is not null) {
        // A strongly typed id (a keyed row-key part, #3013) is stored as the scalar it wraps, through its Value and From.
        sb.AppendLine($"        .HasColumnType(\"{columnType}\")");
        sb.AppendLine($"        .HasConversion(id => id.Value, value => {field.TypeName}.From(value));");
      } else if (field.EnumScalarType is { } scalar && string.IsNullOrWhiteSpace(field.ColumnType)) {
        // An enumeration is stored as its underlying number. The conversion is explicit: left to convention,
        // EF Core picks its enum conversion from the column type, and a text column made it store the name.
        sb.AppendLine($"        .HasColumnType(\"{columnType}\")");
        sb.AppendLine($"        .HasConversion<global::{scalar}>();");
      } else {
        sb.AppendLine($"        .HasColumnType(\"{columnType}\");");
      }
      sb.AppendLine();

      if (field.IsSharedVector) {
        // A shared vector (#2629): the row holds its reference, written as a null beside the vector so every writer
        // names both columns; the trigger moves the vector into the vector table and writes the hash.
        sb.AppendLine($"      entity.Property<byte[]?>(\"{SharedVectorSql.HashColumn(field.ColumnName)}\")");
        sb.AppendLine($"        .HasColumnName(\"{SharedVectorSql.HashColumn(field.ColumnName)}\")");
        sb.AppendLine("        .HasColumnType(\"bytea\");");
        // The vector table, which a search over the settled field is driven by: its vector index is the declared one.
        sb.AppendLine($"      global::Whizbang.Data.EFCore.Postgres.SharedVectorModel.Map(modelBuilder, \"{SharedVectorSql.VectorTable(tableName, field.ColumnName)}\", {field.VectorDimensions.GetValueOrDefault()});");
        sb.AppendLine();
        continue;
      }

      _appendPhysicalFieldIndexes(sb, field, tableName, keepsLives);
    }

    if (physicalFields.Any(f => f.IsSharedVector)) {
      // The row is mapped to its write view (#2773, owner decision D3), which reads each shared vector where it is and
      // writes through to the store (EF Core 10 cannot read a JSON complex property of a row mapped to a table and a view
      // at once); only the framework writes it. The store is recorded for the framework's own SQL, which addresses it.
      sb.AppendLine($"      entity.ToTable(\"{SharedVectorSql.WriteView(tableName)}\", t => t.ExcludeFromMigrations());");
      sb.AppendLine($"      entity.HasAnnotation(\"{SharedVectorSql.TABLE_ANNOTATION}\", \"{PerspectiveTableNaming.StoreName(tableName)}\");");
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Appends the index a physical field declares, if any: a plain or unique index, or a vector index.
  /// </summary>
  private static void _appendPhysicalFieldIndexes(StringBuilder sb, PhysicalFieldInfo field, string tableName, bool keepsLives) {
    // Generate index if configured
    if (field.IsIndexed && !field.IsVector) {
      var indexName = $"ix_{tableName}_{field.ColumnName}";
      if (field.IsUnique) {
        sb.AppendLine($"      entity.HasIndex(\"{field.ColumnName}\")");
        sb.AppendLine($"        .HasDatabaseName(\"{indexName}\")");
        // #3063: a value is unique among the live records; a keyed model keeps no lives, so its index has no filter.
        sb.AppendLine(keepsLives ? "        .IsUnique()\n        .HasFilter(\"deleted_id = '00000000-0000-0000-0000-000000000000'\");" : "        .IsUnique();");
      } else {
        sb.AppendLine($"      entity.HasIndex(\"{field.ColumnName}\")");
        sb.AppendLine($"        .HasDatabaseName(\"{indexName}\");");
      }
      sb.AppendLine();
    }

    // Generate vector index if configured
    if (field.IsVector && field.IsIndexed && field.VectorIndexType != GeneratorVectorIndexType.None) {
      var indexName = $"ix_{tableName}_{field.ColumnName}_vec";
      var indexMethod = field.VectorIndexType == GeneratorVectorIndexType.HNSW ? "hnsw" : "ivfflat";
      var opClass = _getVectorOperatorClass(field.VectorDistanceMetric);

      sb.AppendLine($"      entity.HasIndex(\"{field.ColumnName}\")");
      sb.AppendLine($"        .HasDatabaseName(\"{indexName}\")");
      sb.AppendLine($"        .HasMethod(\"{indexMethod}\")");
      sb.AppendLine($"        .HasOperators(\"{opClass}\");");
      sb.AppendLine();
    }
  }

  private const string COLUMN_CONVERTER =
    "global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.ColumnConverterFor";

  /// <summary>Whether a promoted field is a jsonb column, declared or defaulted for an object, list or dictionary.</summary>
  private static bool _isJsonbColumn(PhysicalFieldInfo field) => PhysicalFieldScalar.IsJsonb(field.ColumnType);

  /// <summary>
  /// The statements that keep promoted jsonb fields out of the mapped document, one per field.
  /// </summary>
  /// <remarks>
  /// The column is where such a field is read from: the hydrators copy it into the model. Mapped as
  /// part of the document as well, the field would have a second, competing reader of the same value.
  /// </remarks>
  private static string _generateDocumentExclusions(ImmutableArray<PhysicalFieldInfo> physicalFields) {
    var sb = new StringBuilder();
    foreach (var field in physicalFields) {
      if (_isJsonbColumn(field)) {
        sb.Append($"d.Ignore(\"{field.PropertyName}\"); ");
      }
    }

    return sb.ToString();
  }

  /// <summary>
  /// Gets the EF Core column type for a physical field.
  /// </summary>
  private static string _getEFCoreColumnType(PhysicalFieldInfo field) {
    if (field.IsVector && field.VectorDimensions.HasValue) {
      return $"vector({field.VectorDimensions.Value})";
    }

    // The author's own type wins over the derived one. Checked before the switch rather than as its
    // default arm, because the switch's fallback is text: a type it does not recognize would
    // otherwise silently become text, which is how an array column becomes a delimited string.
    if (!string.IsNullOrWhiteSpace(field.ColumnType)) {
      return field.ColumnType!;
    }

    // Normalize the type name
    // An enumeration is stored as its underlying number, so its column is typed from that scalar.
    var typeName = (field.EnumScalarType ?? field.IdScalarType ?? field.TypeName)
        .Replace(GLOBAL_PREFIX, "")
        .TrimEnd('?');

    return EFCoreColumnTypeFor(typeName);
  }

  /// <summary>
  /// The PostgreSQL column type the EF Core model claims gives a physical field whose CLR type renders as
  /// <paramref name="typeName"/> (no <c>global::</c> prefix, no nullable suffix). The match is
  /// exact and ordinal: a name that is not one of the mapped types, however close, is
  /// <c>text</c>.
  /// </summary>
  /// <remarks>
  /// Public rather than private so a test can pin the whole table, including the names the
  /// generator rarely or never renders (most CLR spellings of the keyword types) and the near misses that
  /// must fall through to the default. Not internal because InternalsVisibleTo on this assembly
  /// exposes its polyfills to the test project. This assembly ships as an analyzer, so its public
  /// surface is not a consumer API.
  /// </remarks>
  /// <tests>tests/Whizbang.Generators.Tests/GeneratorColumnTypeTableTests.cs:EFCoreColumnType_MapsEveryKnownNameAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/GeneratorColumnTypeTableTests.cs:EFCoreColumnType_NearMissNames_FallBackToDefaultAsync</tests>
  public static string EFCoreColumnTypeFor(string typeName) {
    return typeName switch {
      // A declared length is carried by a check constraint rather than by the column's type, so the
      // column is text here as it is in the table. Claiming a limited type while the table holds
      // text is what made the model and the database describe different columns.
      "System.String" or "string" => "text",
      "System.Int32" or "int" => "integer",
      "System.Int64" or "long" => "bigint",
      "System.Int16" or "short" => "smallint",
      "System.Decimal" or "decimal" => "decimal",
      "System.Double" or "double" => "double precision",
      "System.Single" or "float" => "real",
      "System.Boolean" or "bool" => "boolean",
      "System.Guid" => "uuid",
      // The table creates a DateTime column as timestamptz, and the model has to describe the same column:
      // claimed as timestamp, Npgsql refuses a UTC value on the change-tracker write.
      "System.DateTime" => "timestamptz",
      "System.DateTimeOffset" => "timestamptz",
      "System.DateOnly" => "date",
      "System.TimeOnly" => "time",
      _ => "text" // Default fallback
    };
  }

  /// <summary>
  /// Gets the C# type for a physical field shadow property.
  /// </summary>
  private static string _getCSharpType(PhysicalFieldInfo field) {
    if (field.IsVector) {
      return "global::Pgvector.Vector?";
    }

    // Use the model's declared type directly — preserves nullability from the model.
    // If the model says Guid (non-nullable), the shadow property should also be Guid.
    // If the model says Guid? (nullable), the shadow property should also be Guid?.
    // Kept fully qualified (#2400): written without global::, System.X binds to a System namespace beside the
    // consumer's.
    return field.TypeName;
  }

  /// <summary>
  /// Gets the pgvector operator class for a distance metric.
  /// </summary>
  private static string _getVectorOperatorClass(GeneratorVectorDistanceMetric? metric) {
    return metric switch {
      GeneratorVectorDistanceMetric.L2 => "vector_l2_ops",
      GeneratorVectorDistanceMetric.InnerProduct => "vector_ip_ops",
      GeneratorVectorDistanceMetric.Cosine => "vector_cosine_ops",
      _ => "vector_cosine_ops" // Default to cosine
    };
  }

  /// <summary>
  /// Generates the ModelBuilder extension method with EF Core configuration for all Whizbang entities.
  /// Includes: discovered PerspectiveRow&lt;TModel&gt; entities + fixed entities (Inbox, Outbox, EventStore).
  /// Uses template system for code generation.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedCode_ImplementsIDiagnosticsInterfaceAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_HasCorrectGeneratorNameAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_ReportsCorrectPerspectiveCountAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:LogDiscoveryDiagnostics_OutputsPerspectiveDetailsAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_WithNoPerspectives_ReportsZeroAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_DeduplicatesPerspectivesAsync</tests>
  private static void _generateModelBuilderExtension(
      SourceProductionContext context,
      ImmutableArray<PerspectiveInfo> perspectives,
      string? schema) {

    _reportPerspectiveDiscoveryDiagnostic(context, perspectives.Length);

    // Deduplicate perspectives by ModelTypeName (multiple perspectives might use same model type)
    var uniquePerspectives = perspectives
        .GroupBy(p => p.ModelTypeName)
        .Select(g => g.First())
        .ToImmutableArray();

    _reportGeneratorExecutedDiagnostic(context, uniquePerspectives.Length, perspectives.Length);

    var assembly = typeof(EFCorePerspectiveConfigurationGenerator).Assembly;
    var template = _loadAndPrepareTemplate(assembly, uniquePerspectives);
    var effectiveSchema = schema ?? "public";

    template = _applyPerspectiveConfigurations(template, assembly, uniquePerspectives, effectiveSchema);
    template = _applyVectorExtensionConfig(template, uniquePerspectives);
    template = _applyDiagnosticsAndPlaceholders(template, uniquePerspectives, perspectives.Length, effectiveSchema);

    context.AddSource("WhizbangModelBuilderExtensions.g.cs", template);
  }

  /// <summary>
  /// Reports the WHIZ701 perspective discovery diagnostic.
  /// </summary>
  private static void _reportPerspectiveDiscoveryDiagnostic(SourceProductionContext context, int perspectiveCount) {
    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.EFCorePerspectiveDiscovery, Location.None, perspectiveCount));
  }

  /// <summary>
  /// Reports the EFCORE000 generator executed diagnostic.
  /// </summary>
  private static void _reportGeneratorExecutedDiagnostic(
      SourceProductionContext context,
      int uniqueCount,
      int totalCount) {
    var runningDescriptor = new DiagnosticDescriptor(
        id: "EFCORE000",
        title: "EF Core Configuration Generator Executed",
        messageFormat: "Whizbang EF Core generator discovered {0} unique model type(s) from {1} perspective(s) + 4 fixed entities (Inbox, Outbox, EventStore, ServiceInstance)",
        category: "Whizbang.Generator",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true);
    context.ReportDiagnostic(Diagnostic.Create(runningDescriptor, Location.None, uniqueCount, totalCount));
  }

  /// <summary>
  /// Loads the main EF Core configuration template and applies the header and perspective count.
  /// </summary>
  private static string _loadAndPrepareTemplate(
      System.Reflection.Assembly assembly,
      ImmutableArray<PerspectiveInfo> uniquePerspectives) {
    var template = TemplateUtilities.GetEmbeddedTemplate(
        assembly,
        "EFCoreConfigurationTemplate.cs",
        "Whizbang.Data.EFCore.Postgres.Generators.Templates"
    );

    template = TemplateUtilities.ReplaceRegion(
        template,
        "HEADER",
        $"// <auto-generated/>\n// Generated by Whizbang.Data.EFCore.Postgres.Generators.EFCorePerspectiveConfigurationGenerator by {TemplateUtilities.GetDeterministicBuildStamp(typeof(EFCorePerspectiveConfigurationGenerator).Assembly)}\n// DO NOT EDIT - Changes will be overwritten\n#nullable enable"
    );

    template = template.Replace("__PERSPECTIVE_COUNT__", uniquePerspectives.Length.ToString(CultureInfo.InvariantCulture));
    return template;
  }

  /// <summary>
  /// Generates and applies perspective entity configurations to the template.
  /// </summary>
  private static string _applyPerspectiveConfigurations(
      string template,
      System.Reflection.Assembly assembly,
      ImmutableArray<PerspectiveInfo> uniquePerspectives,
      string effectiveSchema) {
    var perspectiveConfigs = new StringBuilder();
    if (uniquePerspectives.Length > 0) {
      perspectiveConfigs.AppendLine("  // ===== Discovered Perspective Entities =====");
      perspectiveConfigs.AppendLine();

      foreach (var perspective in uniquePerspectives) {
        var config = _generateSinglePerspectiveConfig(assembly, perspective, effectiveSchema);
        perspectiveConfigs.AppendLine(TemplateUtilities.IndentCode(config, "  "));
        perspectiveConfigs.AppendLine();
      }
    }

    return TemplateUtilities.ReplaceRegion(template, "PERSPECTIVE_CONFIGURATIONS", perspectiveConfigs.ToString());
  }

  /// <summary>
  /// Generates the configuration snippet for a single perspective entity.
  /// </summary>
  private static string _generateSinglePerspectiveConfig(
      System.Reflection.Assembly assembly,
      PerspectiveInfo perspective,
      string effectiveSchema) {
    var snippetName = perspective.HasPolymorphicProperties
        ? "PERSPECTIVE_ENTITY_CONFIG_POLYMORPHIC_SNIPPET"
        : "PERSPECTIVE_ENTITY_CONFIG_SNIPPET";
    var snippet = TemplateUtilities.ExtractSnippet(
        assembly,
        "EFCoreSnippets.cs",
        snippetName,
        "Whizbang.Data.EFCore.Postgres.Generators.Templates.Snippets"
    );

    var physicalFieldConfigs = _generatePhysicalFieldConfigurations(perspective.PhysicalFields, perspective.TableName, perspective.RowKeyColumns is null);

    // No temporal conversion is emitted. The canonical temporal form is applied by a convention
    // every generated context carries, which walks the model Entity Framework built and so reaches
    // inherited, nested and collection-element temporals a discovery here never saw.
    // The polymorphic model's whole-document index answers the lookups the schema's own does, so it
    // follows the same [PerspectiveQueries] declaration. Only the polymorphic snippet carries the
    // placeholder; the standard one declares its document indexes in the schema script instead.
    var dataIndex = perspective.BuildsDataIndex
        ? "entity.HasIndex(e => e.Data).HasMethod(\"gin\");"
        : "// No whole-document index: the model does not declare [PerspectiveQueries(MatchOnAnyField = true)].";

    return snippet
        .Replace("__MODEL_TYPE__", perspective.ModelTypeName)
        .Replace("__STORE_NAME__", PerspectiveTableNaming.StoreName(perspective.TableName))
        .Replace("__TABLE_NAME__", perspective.TableName)
        .Replace("__SCHEMA__", effectiveSchema)
        .Replace("__DATA_GIN_INDEX__", dataIndex)
        .Replace("__PHYSICAL_FIELD_CONFIGS__", physicalFieldConfigs + _compositeKeyOf(perspective))
        .Replace("/*__DATA_EXCLUSIONS__*/", _generateDocumentExclusions(perspective.PhysicalFields))
        .Replace("/*__DATA_PROPERTY_ACCESS__*/", _dataPropertyAccess(perspective))
        .Replace("entity.HasKey(e => e.Id);", _keyOf(perspective));
  }

  // upstream-workaround: dotnet/efcore#40022 (DeletedAt and the life key are members of the generic row, reached through their properties)
  /// <summary>
  /// The entity's key: the stream id for an ordinary perspective row; for a keyed model's row (#3013), the stream id and
  /// each row-key column in order, matching the table's composite primary key.
  /// </summary>
  /// <remarks>A keyed row's key names its row-key columns, so it is declared after them, at the end of the configuration.</remarks>
  private static string _keyOf(PerspectiveInfo perspective) =>
    perspective.RowKeyColumns is null
      ? "// #3063: a stream's records are keyed by the stream and their life: the deleting event's id, the sentinel on the\n"
        + "      // live record. The life is a hidden, storage-only property of the row (#3319), mapped here and nowhere by\n"
        + "      // convention, reached through its accessor so native AOT can map it; DeletedId reads it.\n"
        + "      entity.Property(e => e.StorageOnlyLifeKey).HasColumnName(\"deleted_id\")"
        + ".UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);\n"
        + "      entity.Property(e => e.DeletedAt).HasColumnName(\"deleted_at\")"
        + ".UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);\n"
        + "      entity.HasKey(\"Id\", \"StorageOnlyLifeKey\");"
      : "// Keyed model (#3013): the composite key is declared after its columns.";

  /// <summary>A keyed model's composite key (#3013): the stream id, then each row-key column in order.</summary>
  private static string _compositeKeyOf(PerspectiveInfo perspective) =>
    perspective.RowKeyColumns is { } columns
      ? $"      entity.HasKey(\"Id\", {string.Join(", ", columns.Select(static c => $"\"{c}\""))});\n"
      : "";

  /// <summary>
  /// Applies vector extension configuration to the template based on whether any perspectives have vector fields.
  /// </summary>
  private static string _applyVectorExtensionConfig(
      string template,
      ImmutableArray<PerspectiveInfo> uniquePerspectives) {
    var hasVectorFields = uniquePerspectives.Any(p => p.PhysicalFields.Any(f => f.IsVector));
    var vectorExtensionConfig = hasVectorFields
        ? "    // Auto-configured: pgvector extension required for [VectorField] columns\n    modelBuilder.HasPostgresExtension(\"vector\");\n"
        : "// No vector fields detected - pgvector extension not required\n";
    return TemplateUtilities.ReplaceRegion(template, "VECTOR_EXTENSION_CONFIG", vectorExtensionConfig);
  }

  /// <summary>
  /// Applies diagnostics list and remaining placeholder replacements to the template.
  /// </summary>
  private static string _applyDiagnosticsAndPlaceholders(
      string template,
      ImmutableArray<PerspectiveInfo> uniquePerspectives,
      int totalPerspectiveCount,
      string effectiveSchema) {
    var diagnosticList = _generateDiagnosticPerspectiveList(uniquePerspectives, totalPerspectiveCount);
    template = TemplateUtilities.ReplaceRegion(template, "DIAGNOSTIC_PERSPECTIVE_LIST", diagnosticList);

    // Deterministic: wall-clock here would change the compiled output hash every build.
    var timestamp = TemplateUtilities.GetDeterministicBuildStamp(typeof(EFCorePerspectiveConfigurationGenerator).Assembly);
    template = template.Replace("__TIMESTAMP__", timestamp);

    var totalEntityCount = uniquePerspectives.Length + 4; // perspectives + inbox + outbox + eventstore + serviceinstance
    template = template.Replace("__TOTAL_ENTITY_COUNT__", totalEntityCount.ToString(CultureInfo.InvariantCulture));

    // CRITICAL: Replace __SCHEMA__ placeholder for infrastructure configuration call
    // Without this, ConfigureWhizbangInfrastructure receives literal "__SCHEMA__" string
    template = template.Replace("__SCHEMA__", effectiveSchema);

    return template;
  }

  /// <summary>
  /// Generates the diagnostic perspective list for logger output in generated code.
  /// </summary>
  private static string _generateDiagnosticPerspectiveList(
      ImmutableArray<PerspectiveInfo> uniquePerspectives,
      int totalPerspectiveCount) {

    var sb = new StringBuilder();

    if (uniquePerspectives.Length > 0) {
      if (uniquePerspectives.Length == totalPerspectiveCount) {
        sb.AppendLine($"    logger.LogInformation(\"Discovered Perspectives: {uniquePerspectives.Length} perspective(s)\");");
      } else {
        sb.AppendLine($"    logger.LogInformation(\"Discovered Perspectives: {uniquePerspectives.Length} unique model type(s) from {totalPerspectiveCount} perspective(s)\");");
      }
      sb.AppendLine("    logger.LogInformation(\"\");");

      foreach (var perspective in uniquePerspectives) {
        sb.AppendLine($"    logger.LogInformation(\"  - {perspective.ModelTypeName} (table: {perspective.TableName})\");");
      }
    } else {
      sb.AppendLine("    logger.LogInformation(\"Discovered Perspectives: 0 perspective(s)\");");
    }

    return sb.ToString();
  }
}
