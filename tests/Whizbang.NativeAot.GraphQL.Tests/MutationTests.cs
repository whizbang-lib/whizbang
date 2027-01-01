// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>
/// A Whizbang-generated GraphQL mutation under native AOT (#3142): the field is declared through the descriptor with a
/// generated resolver delegate, its input is parsed into the command, and the command reaches its receptor through the
/// generated dispatcher.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLMutationTypeGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Mutations/GraphQLMutationBase.cs</code-under-test>
[NotInParallel(nameof(MutationTests))]
public class MutationTests {
  [Test]
  public async Task GeneratedMutation_DispatchesTheCommandToItsReceptorAndAnswersItsResultAsync() {
    PlaceOrderReceptor.LastCommand = null;

    var result = await NativeGraphQL.ExecuteAsync(
      """mutation { placeOrder(command: { customerId: "customer-7", quantity: 4 }) { status customerId quantity } }""");

    await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
    await Assert.That(result.GetProperty("data").GetRawText()).IsEqualTo(
      """{"placeOrder":{"status":"placed","customerId":"customer-7","quantity":4}}""");
    await Assert.That(PlaceOrderReceptor.LastCommand?.CustomerId).IsEqualTo("customer-7");
    await Assert.That(PlaceOrderReceptor.LastCommand?.Quantity).IsEqualTo(4);
  }
}
