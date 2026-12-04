// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A generated runner registers the order guarantee its perspective declares with <c>[PerspectiveOrderGuarantee]</c>
/// (#2788), under the perspective's name, so the worker knows which pairs' row writes to fence without reflection. A
/// perspective that declares none registers nothing and takes the service's guarantee.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerGenerator.cs</code-under-test>
public class PerspectiveOrderGuaranteeGeneratorTests {
  private const string REGISTER = "global::Whizbang.Core.Perspectives.PerspectiveOrderGuarantees.Register(_archivedStreamRowsName, ";

  private static string _runner(string attribute) {
    var source = $$"""
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestNamespace {
  public record OrderPlaced : IEvent {
    [StreamId]
    public Guid OrderId { get; init; }
  }

  public record OrderModel {
    [StreamId]
    public Guid OrderId { get; init; }
  }

  {{attribute}}
  public class OrderPerspective : IPerspectiveFor<OrderModel, OrderPlaced> {
    public OrderModel Apply(OrderModel currentData, OrderPlaced @event) => currentData;
  }
}
""";
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(source);
    return GeneratorTestHelper.GetRunnerSource(result, "OrderPerspectiveRunner.g.cs")!;
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task APerspectiveThatDeclaresNeverShowsStaleOrder_IsRegisteredWithItAsync() {
    var runner = _runner("[PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.NeverShowsStaleOrder)]");

    await Assert.That(runner).Contains("internal static void _registerOrderGuarantee() =>");
    await Assert.That(runner).Contains(REGISTER + "(global::Whizbang.Core.Perspectives.PerspectiveOrderGuarantee)1);");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task APerspectiveThatDeclaresRepairsAfter_IsRegisteredWithIt_SoAStrictServiceDoesNotOverrideItAsync() {
    var runner = _runner("[PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.RepairsAfter)]");

    await Assert.That(runner).Contains(REGISTER + "(global::Whizbang.Core.Perspectives.PerspectiveOrderGuarantee)0);");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task APerspectiveThatDeclaresNone_RegistersNothing_AndTakesTheServicesAsync() {
    var runner = _runner("");

    await Assert.That(runner).DoesNotContain("_registerOrderGuarantee");
  }
}
