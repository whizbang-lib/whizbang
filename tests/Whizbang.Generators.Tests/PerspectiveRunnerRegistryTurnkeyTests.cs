// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Tests that <see cref="PerspectiveRunnerRegistryGenerator"/> emits turnkey registration metadata
/// needed by driver-neutral runners and Dapper perspective associations:
/// <c>ServiceName</c>, <c>KeepsNoRewindFloor</c>, and <c>TryAddPerspectiveStore&lt;TModel&gt;</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerRegistryGenerator.cs</code-under-test>
public class PerspectiveRunnerRegistryTurnkeyTests {
  private const string REGISTRY = "PerspectiveRunnerRegistry.g.cs";

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_EmitsServiceNameAndKeepsNoRewindFloor_OnRegistrationInfoAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

[Ephemeral]
public record TempPing : IEvent { [StreamId] public Guid StreamId { get; init; } }
public record DurableOrderCreated : IEvent { [StreamId] public Guid StreamId { get; init; } }
public record PingModel { [StreamId] public Guid StreamId { get; init; } }
public record OrderModel { [StreamId] public Guid StreamId { get; init; } }

public class EphemeralOnlyPerspective : IPerspectiveFor<PingModel, TempPing> {
  public PingModel Apply(PingModel currentData, TempPing @event) => currentData;
}

public class DurableOrderPerspective : IPerspectiveFor<OrderModel, DurableOrderCreated> {
  public OrderModel Apply(OrderModel currentData, DurableOrderCreated @event) => currentData;
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY);
    await Assert.That(registry).Contains("ServiceName = \"TestAssembly\"");
    await Assert.That(registry).Contains("KeepsNoRewindFloor = true");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_EmitsTryAddPerspectiveStore_OncePerDistinctModelAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public record OrderCreated : IEvent { [StreamId] public Guid OrderId { get; init; } }
public record OrderModel { [StreamId] public Guid OrderId { get; init; } }

public class FirstOrderPerspective : IPerspectiveFor<OrderModel, OrderCreated> {
  public OrderModel Apply(OrderModel currentData, OrderCreated @event) => currentData;
}

public class SecondOrderPerspective : IPerspectiveFor<OrderModel, OrderCreated> {
  public OrderModel Apply(OrderModel currentData, OrderCreated @event) => currentData;
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY);
    var storeRegistrations = registry.Split('\n')
      .Where(l => l.Contains("TryAddPerspectiveStore<global::TestNamespace.OrderModel>(services)", StringComparison.Ordinal))
      .ToList();
    await Assert.That(storeRegistrations.Count).IsEqualTo(1)
      .Because("two perspectives sharing a model register one IPerspectiveStore<TModel>");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ServiceRequirementsGenerator_IgnoresOpenGenericFactoryRegistrationsAsync() {
    const string source = """
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public static class OpenGenericExtensions {
  public static void TryAddStore<TModel>(this IServiceCollection services) where TModel : class {
    services.TryAddScoped<IPerspectiveStore<TModel>>(static sp =>
      sp.GetRequiredService<IPerspectiveStoreFactory>().Create<TModel>(sp));
  }
}
""";

    var result = GeneratorTestHelper.RunGenerator<ServiceRequirementsGenerator>(source);
    var requirements = GeneratorTestHelper.GetRequiredGeneratedSource(result, "WhizbangServiceRequirements.g.cs");

    await Assert.That(requirements).DoesNotContain("TModel");
  }
}
