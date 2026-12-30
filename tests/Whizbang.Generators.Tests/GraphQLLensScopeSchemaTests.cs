// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Runtime.Loader;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Transports.HotChocolate;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// End-to-end tests for the field set a [GraphQLLens] exposes. Each test runs the generator over a
/// lens declaration, compiles the generated code against the real HotChocolate and Whizbang
/// assemblies, builds a schema from it and reads the exposed field set back out of that schema.
/// A string match on the generated source cannot tell whether a field reaches the schema; the built
/// schema can.
/// </summary>
/// <tests>Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</tests>
[Category("Generators")]
[Category("GraphQL")]
public class GraphQLLensScopeSchemaTests {
  private static readonly string[] _allRowFields = ["createdAt", "data", "id", "metadata", "scope", "updatedAt", "version"];
  private static readonly string[] _dataOnlyFields = ["data"];
  private static readonly string[] _noDataFields = ["createdAt", "id", "metadata", "scope", "updatedAt", "version"];
  private static readonly string[] _dataAndSystemFields = ["createdAt", "data", "id", "updatedAt", "version"];
  private static readonly string[] _dataAndMetadataFields = ["data", "metadata"];
  private static readonly string[] _nameOnly = ["name"];

  [Test]
  [RequiresAssemblyFiles]
  public async Task DataOnlyLens_ExposesOnlyDataAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(_filterFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(_sortFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task NoDataLens_ExposesEverythingButDataAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.NoData)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_noDataFields);
    await Assert.That(_filterFieldNames(schema, "items")).IsEquivalentTo(_noDataFields);
    await Assert.That(_sortFieldNames(schema, "items")).IsEquivalentTo(_noDataFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AllLens_ExposesEveryRowPartAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.All)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_allRowFields);
    await Assert.That(_filterFieldNames(schema, "items")).IsEquivalentTo(_allRowFields);
    await Assert.That(_sortFieldNames(schema, "items")).IsEquivalentTo(_allRowFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task CombinedFlagsLens_ExposesExactlyTheCombinedPartsAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.Data | GraphQLLensScopes.SystemFields)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataAndSystemFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnsetScope_WithDefaultOptions_FallsBackToDataOnlyAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items")]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(_filterFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(_sortFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnsetScope_HonorsANonDefaultDefaultScopeAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.None)]""",
        options => options.DefaultScope = GraphQLLensScopes.Data | GraphQLLensScopes.Metadata);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataAndMetadataFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ExplicitScope_IsNotOverriddenByDefaultScopeAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly)]""",
        options => options.DefaultScope = GraphQLLensScopes.All);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnsetScope_WithDefaultScopeNone_FailsClosedToDataAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items")]""",
        options => options.DefaultScope = GraphQLLensScopes.None);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnsetScope_WithUnknownDefaultScope_FailsClosedToDataAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items")]""",
        options => options.DefaultScope = GraphQLLensScopes.All | (GraphQLLensScopes)16);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnknownDeclaredScope_FailsClosedToDataAsync() {
    // All four known parts plus an undefined bit: an unrecognized value never widens what is exposed.
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items", Scope = (GraphQLLensScopes)31)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnsetScope_WithoutWhizbangOptionsRegistered_FallsBackToDataOnlyAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items")]""", configure: null, registerWhizbangLenses: false);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task FilterAndSortExclusionOptions_NarrowOnlyTheInputTypesAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.All)]""",
        options => {
          options.IncludeMetadataInFilters = false;
          options.IncludeScopeInFilters = false;
        });

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_allRowFields);
    await Assert.That(_filterFieldNames(schema, "items")).IsEquivalentTo(_dataAndSystemFields);
    await Assert.That(_sortFieldNames(schema, "items")).IsEquivalentTo(_dataAndSystemFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task UnpagedLens_ListElementTypeIsScopedAsync() {
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly, EnablePaging = false, EnableFiltering = false, EnableSorting = false)]""");

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(schema.QueryType.Fields["items"].Type.IsListType()).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TwoLensesOverOneModel_EachKeepsItsOwnScopeAsync() {
    var schema = await _buildSchemaAsync(
        """
        [GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly)]
        public interface IItemLens : ILensQuery<ItemModel> { }

        [GraphQLLens(QueryName = "adminItems", Scope = GraphQLLensScopes.All)]
        public interface IAdminItemLens : ILensQuery<ItemModel> { }
        """,
        configure: _ => { },
        registerWhizbangLenses: true,
        declarationIsComplete: true);

    await Assert.That(_rowFieldNames(schema, "items")).IsEquivalentTo(_dataOnlyFields);
    await Assert.That(_rowFieldNames(schema, "adminItems")).IsEquivalentTo(_allRowFields);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task DataOnlyLens_SchemaHasNoUnscopedRowTypeAsync() {
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly)]""");

    // No output type anywhere in the schema may carry the row's tenancy scope for a data-only lens.
    var typesWithScopeField = schema.Types
        .OfType<ObjectType>()
        .Where(t => !t.Name.StartsWith("__", StringComparison.Ordinal) && t.Fields.ContainsField("scope") && t.Fields.ContainsField("data"))
        .Select(t => t.Name)
        .ToArray();
    await Assert.That(typesWithScopeField).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ProtectedModelField_IsMaskableAndLeftOutOfTheLensFilterAndSortInputsAsync() {
    // The interceptor AddWhizbangLenses registers reaches the model type behind the generated row's data
    // field: the protected field is nullable (Hide returns null) and cannot be filtered or sorted by.
    var schema = await _buildSchemaAsync(
        """[GraphQLLens(QueryName = "items", Scope = GraphQLLensScopes.DataOnly)]""",
        modelMembers: """
          [Whizbang.Core.Security.Attributes.FieldPermission("pii:view")]
          public string Secret { get; set; } = "";
          """);

    var data = (ObjectType)_rowType(schema, "items").Fields["data"].Type.NamedType();
    await Assert.That(data.Fields["secret"].Type.IsNonNullType()).IsFalse();
    await Assert.That(data.Fields["name"].Type.IsNonNullType()).IsTrue();
    await Assert.That(_dataInputFieldNames(schema, "items", "where")).IsEquivalentTo(_nameOnly);
    await Assert.That(_dataInputFieldNames(schema, "items", "order")).IsEquivalentTo(_nameOnly);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedLensField_BindsNoMemberAsync() {
    // A field HotChocolate binds from a C# member compiles its resolver by reflection at run time, which native AOT
    // cannot run (#3142). The generated lens field resolves the lens through a delegate the generator writes.
    var schema = await _buildSchemaAsync("""[GraphQLLens(QueryName = "items")]""");

    var field = schema.QueryType.Fields["items"];
    await Assert.That(field.Member).IsNull();
    await Assert.That(field.ResolverMember).IsNull();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedLensField_ResolvesTheLensQueryPagedFilteredAndSortedAsync() {
    var executor = await _buildExecutorAsync("""[GraphQLLens(QueryName = "items", DefaultPageSize = 2)]""");

    var result = await executor.ExecuteAsync(
      "{ items(where: { data: { name: { neq: \"b\" } } }, order: { data: { name: DESC } }) { nodes { data { name } } pageInfo { hasNextPage } } }");

    var json = result.ToJson(false);
    await Assert.That(json).IsEqualTo(
      "{\"data\":{\"items\":{\"nodes\":[{\"data\":{\"name\":\"d\"}},{\"data\":{\"name\":\"c\"}}],\"pageInfo\":{\"hasNextPage\":true}}}}");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedLensField_Unpaged_ResolvesTheListAsync() {
    var executor = await _buildExecutorAsync("""[GraphQLLens(QueryName = "items", EnablePaging = false, EnableFiltering = false, EnableSorting = false, EnableProjection = false)]""");

    var result = await executor.ExecuteAsync("{ items { data { name } } }");

    await Assert.That(result.ToJson(false)).IsEqualTo(
      "{\"data\":{\"items\":[{\"data\":{\"name\":\"a\"}},{\"data\":{\"name\":\"b\"}},{\"data\":{\"name\":\"c\"}},{\"data\":{\"name\":\"d\"}}]}}");
    // The descriptor declares the unpaged field's type; nothing infers it from a C# member, so the schema must carry
    // the non-null list of non-null rows the reflected field had.
    await Assert.That(executor.Schema.QueryType.Fields["items"].Type.Print()).IsEqualTo("[ItemsRow!]!");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedLensFields_RegisteredTwice_AreAddedOnceAsync() {
    const string declarations = """
        [GraphQLLens(QueryName = "items")]
        public interface IItemLens : ILensQuery<ItemModel> { }
        """;
    var assembly = _compileWithGenerator(_source(declarations, "", withLens: false));
    var registration = _registration(assembly);
    var builder = new ServiceCollection().AddGraphQL().WithoutRequestTimeLimit().AddQueryType(assembly.GetType("ScopeApp.Query", throwOnError: true)!)
        .AddWhizbangLenses();
    registration.Invoke(null, [builder]);
    registration.Invoke(null, [builder]);

    var schema = await builder.BuildSchemaAsync();

    await Assert.That(schema.QueryType.Fields.Count(f => f.Name == "items")).IsEqualTo(1);
  }

  // --- Harness --------------------------------------------------------------

  [RequiresAssemblyFiles]
  private static async Task<Schema> _buildSchemaAsync(
      string lensDeclaration,
      Action<WhizbangGraphQLOptions>? configure = null,
      bool registerWhizbangLenses = true,
      bool declarationIsComplete = false,
      string modelMembers = "") {
    var declarations = declarationIsComplete
        ? lensDeclaration
        : lensDeclaration + "\npublic interface IItemLens : ILensQuery<ItemModel> { }";
    var assembly = _compileWithGenerator(_source(declarations, modelMembers, withLens: false));
    var queryClrType = assembly.GetType("ScopeApp.Query", throwOnError: true)!;

    var builder = new ServiceCollection().AddGraphQL().WithoutRequestTimeLimit().AddQueryType(queryClrType);
    builder = registerWhizbangLenses
        ? builder.AddWhizbangLenses(configure ?? (_ => { }))
        : builder.AddFiltering().AddSorting().AddProjections();
    _registration(assembly).Invoke(null, [builder]);

    return await builder.BuildSchemaAsync();
  }

  [RequiresAssemblyFiles]
  private static async Task<IRequestExecutor> _buildExecutorAsync(string lensDeclaration) {
    var declarations = lensDeclaration + "\npublic interface IItemLens : ILensQuery<ItemModel> { }";
    var assembly = _compileWithGenerator(_source(declarations, "", withLens: true));
    var services = new ServiceCollection();
    // The lens's own in-memory query answers the field: the EFCore engine's path. The SQL engine's is covered against a
    // database by the two-engine baseline (Whizbang.Transports.HotChocolate.Postgres.Integration.Tests).
    services.Configure<Whizbang.Core.Configuration.WhizbangCoreOptions>(options => options.QueryEngine = Whizbang.Core.Querying.QueryEngine.EFCore);
    services.AddSingleton(
        assembly.GetType("ScopeApp.IItemLens", throwOnError: true)!,
        assembly.GetType("ScopeApp.ItemLens", throwOnError: true)!);
    var builder = services.AddGraphQL().WithoutRequestTimeLimit()
        .AddQueryType(assembly.GetType("ScopeApp.Query", throwOnError: true)!)
        .AddWhizbangLenses();
    _registration(assembly).Invoke(null, [builder]);

    return await builder.BuildRequestExecutorAsync();
  }

  private static System.Reflection.MethodInfo _registration(System.Reflection.Assembly assembly) =>
    assembly
        .GetType("ScopeApp.Generated.WhizbangLensRegistrationExtensions", throwOnError: true)!
        .GetMethod("AddWhizbangLensQueries")!;

  private static string _source(string declarations, string modelMembers, bool withLens) {
    var lens = withLens
        ? """
          public sealed class ItemLens : IItemLens {
            private static readonly PerspectiveRow<ItemModel>[] _rows = [_row("a"), _row("b"), _row("c"), _row("d")];

            private static PerspectiveRow<ItemModel> _row(string name) => new() {
              Id = Guid.Empty,
              Data = new ItemModel { Name = name },
              Metadata = new PerspectiveMetadata(),
              Scope = new PerspectiveScope(),
              CreatedAt = DateTime.UnixEpoch,
              UpdatedAt = DateTime.UnixEpoch,
              Version = 1,
            };

            public IQueryable<PerspectiveRow<ItemModel>> Query => _rows.AsQueryable();
            public IScopedLensAccess<ItemModel> Scope(QueryScope scope) => throw new NotSupportedException();
            public IScopedLensAccess<ItemModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => throw new NotSupportedException();
            public IScopedLensAccess<ItemModel> DefaultScope => throw new NotSupportedException();
            public System.Threading.Tasks.Task<ItemModel?> GetByIdAsync(Guid id, System.Threading.CancellationToken cancellationToken = default) => throw new NotSupportedException();
          }
          """
        : "";
    return $$"""
        using System;
        using System.Linq;
        using Whizbang.Core.Lenses;
        using Whizbang.Transports.HotChocolate;

        namespace ScopeApp;

        public class Query {
          public string Ping => "pong";
        }

        public sealed class ItemModel {
          public string Name { get; set; } = "";
          {{modelMembers}}
        }

        {{declarations}}

        {{lens}}
        """;
  }

  [RequiresAssemblyFiles]
  private static System.Reflection.Assembly _compileWithGenerator(string source) {
    var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Where(path => !System.IO.Path.GetFileName(path).Contains("Generators", StringComparison.Ordinal))
        .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path))
        .ToList();

    var compilation = CSharpCompilation.Create(
        assemblyName: "ScopeApp_" + Guid.NewGuid().ToString("N"),
        syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    _ = CSharpGeneratorDriver.Create(new GraphQLLensTypeGenerator())
        .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

    using var stream = new MemoryStream();
    var emit = output.Emit(stream);
    if (!emit.Success) {
      var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString());
      throw new InvalidOperationException("Generated lens code did not compile:\n" + string.Join("\n", errors));
    }

    stream.Position = 0;
    return AssemblyLoadContext.Default.LoadFromStream(stream);
  }

  private static ObjectType _rowType(Schema schema, string queryField) {
    var named = schema.QueryType.Fields[queryField].Type.NamedType();
    if (named is ObjectType connection && connection.Fields.ContainsField("nodes")) {
      named = connection.Fields["nodes"].Type.NamedType();
    }
    return (ObjectType)named;
  }

  private static string[] _rowFieldNames(Schema schema, string queryField) =>
      [.. _rowType(schema, queryField).Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order(StringComparer.Ordinal)];

  private static string[] _dataInputFieldNames(Schema schema, string queryField, string argument) {
    var row = (InputObjectType)schema.QueryType.Fields[queryField].Arguments[argument].Type.NamedType();
    var data = (InputObjectType)row.Fields["data"].Type.NamedType();
    return [.. data.Fields.Select(f => f.Name).Where(n => n is not ("and" or "or")).Order(StringComparer.Ordinal)];
  }

  private static string[] _filterFieldNames(Schema schema, string queryField) =>
      _inputFieldNames(schema, queryField, "where", exclude: ["and", "or"]);

  private static string[] _sortFieldNames(Schema schema, string queryField) =>
      _inputFieldNames(schema, queryField, "order", exclude: []);

  private static string[] _inputFieldNames(Schema schema, string queryField, string argument, string[] exclude) {
    var input = (InputObjectType)schema.QueryType.Fields[queryField].Arguments[argument].Type.NamedType();
    return [.. input.Fields.Select(f => f.Name).Where(n => !exclude.Contains(n)).Order(StringComparer.Ordinal)];
  }
}
