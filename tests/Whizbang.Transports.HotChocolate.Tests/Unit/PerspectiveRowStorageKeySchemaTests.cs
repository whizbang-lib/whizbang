// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>
/// The soft-delete key of a perspective row (#3319) never reaches a GraphQL schema: not as an output field, a filter
/// field or a sort field, whatever lens scope is the default (every <see cref="GraphQLLensScopes"/> value, All
/// included), on a row type HotChocolate binds implicitly and on a filter or sort input type a host declares. The key is a
/// public property only so native AOT can map it; <c>AddWhizbangLenses</c> leaves it out of every type it builds.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Types/PerspectiveRowStorageKeyTypeInterceptor.cs</code-under-test>
public class PerspectiveRowStorageKeySchemaTests {
  /// <summary>A read model.</summary>
  public sealed class KeyModel {
    /// <summary>A member, so the document is not empty.</summary>
    public string Name { get; set; } = string.Empty;
  }

  /// <summary>A host's own filter input over the row, bound implicitly.</summary>
  public sealed class HostKeyRowFilterInput : global::HotChocolate.Data.Filters.FilterInputType<PerspectiveRow<KeyModel>> {
    /// <inheritdoc />
    protected override void Configure(global::HotChocolate.Data.Filters.IFilterInputTypeDescriptor<PerspectiveRow<KeyModel>> descriptor) =>
      descriptor.Name("HostKeyRowFilterInput");
  }

  /// <summary>A host's own sort input over the row, bound implicitly.</summary>
  public sealed class HostKeyRowSortInput : global::HotChocolate.Data.Sorting.SortInputType<PerspectiveRow<KeyModel>> {
    /// <inheritdoc />
    protected override void Configure(global::HotChocolate.Data.Sorting.ISortInputTypeDescriptor<PerspectiveRow<KeyModel>> descriptor) =>
      descriptor.Name("HostKeyRowSortInput");
  }

  /// <summary>A query that returns rows straight from a resolver, so HotChocolate binds the row implicitly.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1118:Utility classes should not have public constructors", Justification = "HotChocolate instantiates query types.")]
  public sealed class KeyQuery {
    /// <summary>One live and one deleted row.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Resolver shape: HotChocolate binds instance methods.")]
    [UseProjection]
    [UseFiltering]
    [UseSorting]
    public IQueryable<PerspectiveRow<KeyModel>> GetRows() => Rows.AsQueryable();

    /// <summary>Rows filtered and sorted by the host's own input types.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Resolver shape: HotChocolate binds instance methods.")]
    [UseFiltering(typeof(HostKeyRowFilterInput))]
    [UseSorting(typeof(HostKeyRowSortInput))]
    public IQueryable<PerspectiveRow<KeyModel>> GetHostRows() => Rows.AsQueryable();
  }

  internal static readonly Guid Deleting = TrackedGuid.New();

  internal static readonly PerspectiveRow<KeyModel>[] Rows = [
    new() { Id = TrackedGuid.New(), Data = new KeyModel { Name = "live" }, Metadata = new(), Scope = new(), Version = 1 },
    new() { Id = TrackedGuid.New(), Data = new KeyModel { Name = "deleted" }, Metadata = new(), Scope = new(), Version = 2, DeletedId = Deleting },
  ];

  /// <summary>Every lens scope, the presets and All included.</summary>
  public static IEnumerable<GraphQLLensScopes> EveryScope() => Enum.GetValues<GraphQLLensScopes>();

  private static async Task<IRequestExecutor> _executorAsync(GraphQLLensScopes scope) {
    try {
      return await new ServiceCollection()
        .AddGraphQL().WithoutRequestTimeLimit()
        .AddQueryType<KeyQuery>()
        .AddWhizbangLenses(options => options.DefaultScope = scope)
        .BuildRequestExecutorAsync();
    } catch (SchemaException e) {
      // The schema's own errors, so a failure names them.
      throw new InvalidOperationException(string.Join("; ", e.Errors.Select(static error => error.Message)), e);
    }
  }

  [Test]
  [MethodDataSource(nameof(EveryScope))]
  public async Task TheSchema_NamesNoStorageKey_InAnyOutputFilterOrSortTypeAsync(GraphQLLensScopes scope) {
    var executor = await _executorAsync(scope);
    var sdl = executor.Schema.ToString();

    await Assert.That(sdl).DoesNotContain(PerspectiveLives.KEY_MEMBER, StringComparison.OrdinalIgnoreCase)
      .Because($"the storage key never surfaces, with {scope} as the default scope");
    await Assert.That(sdl).Contains("deletedId").Because("the public surface, DeletedId, is unchanged");
    await Assert.That(sdl).Contains("HostKeyRowFilterInput").Because("the host's own input types are in the schema checked");
  }

  private static readonly string[] _rowFields =
    ["createdAt", "data", "deletedAt", "deletedId", "id", "isDeleted", "metadata", "scope", "updatedAt", "version"];

  [Test]
  public async Task TheRowTypes_KeepEveryOtherField_AsBeforeAsync() {
    var executor = await _executorAsync(GraphQLLensScopes.All);
    var row = (ObjectType)executor.Schema.Types.Single(t => t is ObjectType o && o.RuntimeType == typeof(PerspectiveRow<KeyModel>));

    await Assert.That(row.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order().ToList())
      .IsEquivalentTo(_rowFields);
  }

  [Test]
  public async Task AQuery_NamingTheStorageKey_IsRefused_InOutputFilterAndSortAsync() {
    var executor = await _executorAsync(GraphQLLensScopes.All);
    var name = char.ToLowerInvariant(PerspectiveLives.KEY_MEMBER[0]) + PerspectiveLives.KEY_MEMBER[1..];

    var selected = await executor.ExecuteAsync($"{{ rows {{ id {name} }} }}");
    var filtered = await executor.ExecuteAsync($"{{ rows(where: {{ {name}: {{ eq: \"{Guid.Empty}\" }} }}) {{ id }} }}");
    var sorted = await executor.ExecuteAsync($"{{ rows(order: {{ {name}: ASC }}) {{ id }} }}");

    foreach (var result in new[] { selected, filtered, sorted }) {
      await Assert.That(result.ExpectOperationResult().Errors).IsNotNull().And.IsNotEmpty()
        .Because("the key is no field a client can name");
    }
  }

  [Test]
  public async Task AQueryResult_CarriesNoSentinel_ALiveRowShowsNoDeletedIdAsync() {
    var executor = await _executorAsync(GraphQLLensScopes.All);

    var result = await executor.ExecuteAsync("{ rows { id deletedId isDeleted data { name } } }");
    var json = result.ToJson();

    await Assert.That(result.ExpectOperationResult().Errors?.Count ?? 0).IsEqualTo(0).Because(json);
    await Assert.That(json).DoesNotContain(Guid.Empty.ToString()).Because("the sentinel never surfaces");
    await Assert.That(json).Contains($"\"deletedId\": \"{Deleting}\"");
    await Assert.That(json).Contains("\"deletedId\": null");
  }

  /// <summary>A generic type that is not the row, with a member of the key's name.</summary>
  public sealed class LookAlike<T> {
    /// <summary>Named like the key.</summary>
    public Guid StorageOnlyLifeKey { get; set; }

    /// <summary>Keeps the type argument used.</summary>
    public T? Value { get; set; }
  }

  /// <summary>A non-generic type with a member of the key's name.</summary>
  public sealed class PlainLookAlike {
    /// <summary>Named like the key.</summary>
    public Guid StorageOnlyLifeKey { get; set; }
  }

  [Test]
  public async Task IsStorageKey_IsTrueOnlyForTheRowsKey_OfAnyModelAsync() {
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(PerspectiveRow<KeyModel>).GetProperty(PerspectiveLives.KEY_MEMBER))).IsTrue();
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(PerspectiveRow<string>).GetProperty(PerspectiveLives.KEY_MEMBER))).IsTrue().Because("whatever the model");
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(PerspectiveRow<KeyModel>).GetProperty(nameof(PerspectiveRow<>.DeletedId)))).IsFalse();
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(LookAlike<KeyModel>).GetProperty(PerspectiveLives.KEY_MEMBER))).IsFalse().Because("a consumer's own member is theirs");
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(PlainLookAlike).GetProperty(PerspectiveLives.KEY_MEMBER))).IsFalse();
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(
      typeof(PerspectiveRow<KeyModel>).GetMethod(nameof(ToString)))).IsFalse().Because("a method is no key");
    await Assert.That(PerspectiveRowStorageKeyTypeInterceptor.IsStorageKey(null)).IsFalse();
  }
}
