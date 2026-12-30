// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Transports.HotChocolate;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>The state of a shipment: an enum, whose filter input HotChocolate builds with a generic type at run time.</summary>
public enum ShipmentState {
  /// <summary>Not sent yet.</summary>
  Packed,
  /// <summary>On its way.</summary>
  Sent,
}

/// <summary>A row with an enum field, served by its own schema (an enum filter stops schema creation natively).</summary>
[Whizbang.Core.Perspectives.SuppressIndexAdvisory("An in-memory list in a native AOT schema test: no perspective table to index.")]
public sealed class Shipment {
  /// <summary>Filtered as an enum.</summary>
  public required ShipmentState State { get; init; }
}

/// <summary>
/// Value-type filters and sorts, and enum filters, HotChocolate 16 cannot run on a native binary today (#3142, upstream:
/// https://github.com/ChilliCream/graphql-platform/issues/11410). Its
/// <see cref="IQueryable{T}"/> filtering builds a generic method for the operand's type at run time
/// (<c>MethodInfo.MakeGenericMethod</c>), and a list operand's <c>List&lt;T&gt;</c> by <c>Activator.CreateInstance</c>;
/// for a value type the native code for either does not exist. A sort builds its ordering method the same way, and an
/// enum field's filter input type is made from a generic type at run time, which stops schema creation.
/// </summary>
/// <remarks>
/// upstream-workaround: ChilliCream/graphql-platform#11410
/// Each test asserts the failure exactly as it happens now, so it FAILS once HotChocolate fixes the path
/// (https://github.com/ChilliCream/graphql-platform/issues/11410). When one does,
/// turn it into an ordinary test that asserts the filtered rows (as <see cref="FilterSortAndDataLoaderTests"/> does), and
/// say in the changelog that the filter now runs natively. Never skip these: a skipped test cannot report the fix.
/// </remarks>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateWhizbangExtensions.cs</code-under-test>
public class ValueTypeFilterKnownFailureTests {
  private const string NATIVE_CODE_MISSING =
    "is missing native code. MethodInfo.MakeGenericMethod() is not compatible with AOT compilation.";

  [Test]
  public async Task IntFilter_FailsNatively_UntilHotChocolateStopsBuildingTheOperandParameterAtRunTimeAsync() {
    var result = await NativeGraphQL.ExecuteAsync("{ products(where: { stock: { gt: 5 } }) { name } }");

    await Assert.That(NativeGraphQL.FirstExceptionMessage(result)).StartsWith(
      "'HotChocolate.Data.Filters.Expressions.FilterExpressionBuilder.CreateAndConvertParameter[System.Int32](System.Object)' "
      + NATIVE_CODE_MISSING);
    await Assert.That(result.GetProperty("data").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
  }

  [Test]
  public async Task GuidEqualityFilter_FailsNatively_UntilHotChocolateStopsBuildingTheOperandParameterAtRunTimeAsync() {
    var result = await NativeGraphQL.ExecuteAsync(
      $$"""{ products(where: { key: { eq: "{{Catalog.BananaKey}}" } }) { name } }""");

    await Assert.That(NativeGraphQL.FirstExceptionMessage(result)).StartsWith(
      "'HotChocolate.Data.Filters.Expressions.FilterExpressionBuilder.CreateAndConvertParameter[System.Guid](System.Object)' "
      + NATIVE_CODE_MISSING);
    await Assert.That(result.GetProperty("data").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
  }

  [Test]
  public async Task WhizbangIdInFilter_FailsNatively_UntilHotChocolateStopsCreatingTheOperandListAtRunTimeAsync() {
    // The equality filter on the same id runs (FilterSortAndDataLoaderTests); `in` fails before Whizbang's handler is
    // reached, while HotChocolate's input parser creates the List<NativeSkuId> the operand is parsed into.
    var result = await NativeGraphQL.ExecuteAsync(
      $$"""{ products(where: { sku: { in: ["{{Catalog.BananaSku.Value}}"] } }) { name } }""");

    await Assert.That(NativeGraphQL.FirstExceptionMessage(result)).StartsWith(
      "'System.Collections.Generic.List`1[Whizbang.NativeAot.GraphQL.Tests.NativeSkuId]' is missing native code or metadata.");
    await Assert.That(result.GetProperty("data").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
  }

  // An int sort runs natively (the runtime ships the native code for that instantiation); a decimal one does not.
  [Test]
  public async Task DecimalSort_FailsNatively_UntilHotChocolateStopsBuildingTheOrderingMethodAtRunTimeAsync() {
    var result = await NativeGraphQL.ExecuteAsync("{ products(order: { price: DESC }) { name } }");

    var message = NativeGraphQL.FirstExceptionMessage(result);
    await Assert.That(message).StartsWith(
      "'System.Linq.Enumerable.OrderByDescending[Whizbang.NativeAot.GraphQL.Tests.Product,System.Decimal](");
    await Assert.That(message).Contains(NATIVE_CODE_MISSING);
    await Assert.That(result.GetProperty("data").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
  }

  [Test]
  public async Task EnumFilter_FailsSchemaCreationNatively_UntilHotChocolateStopsMakingItsFilterTypeAtRunTimeAsync() {
    // Its own schema: an enum field in a filterable type stops the whole schema from being created.
    var builder = new ServiceCollection()
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddWhizbangLenses()
      .AddQueryType(descriptor => descriptor
        .Name("Query")
        .Field("shipments")
        .Type<ListType<ObjectType<Shipment>>>()
        .UseFiltering<Shipment>()
        .Resolve(_ => new[] { new Shipment { State = ShipmentState.Sent } }));

    var exception = await Assert.ThrowsAsync<SchemaException>(async () => await builder.BuildRequestExecutorAsync());

    await Assert.That(exception!.Errors.Any(error => error.Message.StartsWith(
      "Unable to create instance of type `HotChocolate.Data.Filters.EnumOperationFilterInputType`1[[Whizbang.NativeAot.GraphQL.Tests.ShipmentState",
      StringComparison.Ordinal))).IsTrue();
  }
}
