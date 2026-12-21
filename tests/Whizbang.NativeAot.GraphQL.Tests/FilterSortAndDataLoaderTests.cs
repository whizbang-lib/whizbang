// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>
/// What HotChocolate runs natively over an <see cref="IQueryable{T}"/> with Whizbang's lens conventions (#3142): string
/// filters and sorts, and a <c>[WhizbangId]</c> equality filter, which Whizbang's own handler compares without the
/// generic method HotChocolate would build at run time. And a GreenDonut DataLoader written by HotChocolate's source
/// generator, batching two keys into one load.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateWhizbangExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateWhizbangIdExtensions.cs</code-under-test>
[NotInParallel(nameof(FilterSortAndDataLoaderTests))]
public class FilterSortAndDataLoaderTests {
  [Test]
  public async Task StringFilter_KeepsTheMatchingRowsAsync() {
    var result = await NativeGraphQL.ExecuteAsync(
      """{ eq: products(where: { name: { eq: "apple" } }) { name } contains: products(where: { name: { contains: "an" } }) { name } }""");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo(
      """{"eq":[{"name":"apple"}],"contains":[{"name":"banana"}]}""");
  }

  [Test]
  public async Task StringSort_OrdersTheRowsAsync() {
    var result = await NativeGraphQL.ExecuteAsync("{ products(order: { name: DESC }) { name } }");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo(
      """{"products":[{"name":"carrot"},{"name":"banana"},{"name":"apple"}]}""");
  }

  [Test]
  public async Task WhizbangIdEqualityFilter_KeepsTheRowWithThatIdAsync() {
    var result = await NativeGraphQL.ExecuteAsync(
      $$"""{ products(where: { sku: { eq: "{{Catalog.BananaSku.Value}}" } }) { name } }""");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo("""{"products":[{"name":"banana"}]}""");
  }

  [Test]
  public async Task DataLoader_LoadsTwoKeysOfOneRequestInOneBatchAsync() {
    Catalog.ProductBatches.Clear();

    var result = await NativeGraphQL.ExecuteAsync("{ a: productById(id: 1) { name } b: productById(id: 3) { name } }");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo("""{"a":{"name":"apple"},"b":{"name":"carrot"}}""");
    var batches = Catalog.ProductBatches.ToArray();
    await Assert.That(batches.Length).IsEqualTo(1);
    await Assert.That(string.Join(",", batches[0])).IsEqualTo("1,3");
  }
}
