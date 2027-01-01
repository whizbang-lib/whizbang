// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>
/// Schema creation and a query under native AOT (#3142): HotChocolate 16 creates its type interceptors from Type values
/// and reads its own types by reflection, which the trimming roots Whizbang.Transports.HotChocolate ships keep; the
/// transport's own fields come from HotChocolate's source generator.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateStartupStatusExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateApplyStackExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/buildTransitive/SoftwareExtravaganza.Whizbang.Transports.HotChocolate.targets</code-under-test>
public class SchemaAndQueryTests {
  [Test]
  public async Task Schema_BuildsWithTheTransportFieldsTheApplicationTypesAndTheGeneratedMutationAsync() {
    var sdl = (await NativeGraphQL.ExecutorAsync()).Schema.ToString();

    await Assert.That(sdl).Contains("whizbangStartup: StartupStatusReport");
    await Assert.That(sdl).Contains("whizbangApplyStacks");
    await Assert.That(sdl).Contains("whizbangApplyStackStreams");
    await Assert.That(sdl).Contains("productById(id: Int!): Product");
    await Assert.That(sdl).Contains("products(where: ProductFilterInput");
    await Assert.That(sdl).Contains("placeOrder(command: PlaceOrderCommandInput!): PlaceOrderResult!");
    await Assert.That(sdl).Contains("scalar NativeSkuId");
  }

  [Test]
  public async Task Query_ReadsTheTransportFieldAndAnApplicationFieldAsync() {
    var result = await NativeGraphQL.ExecuteAsync("{ whizbangStartup { fleet { available } } products { name stock } }");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo(
      """{"whizbangStartup":{"fleet":{"available":false}},"products":[{"name":"apple","stock":3},{"name":"banana","stock":12},{"name":"carrot","stock":20}]}""");
  }
}
