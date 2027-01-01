// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated stream model registration (#2640): every perspective keyed by a single stream registers
/// IStreamModel of its model over its runner, so a receptor injects the fold on read with nothing to wire. A model of a
/// global (multi-stream) perspective, or one more than one perspective maintains, gets none: WHIZ901 reports a request
/// for it.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read#registration</docs>
public class PerspectiveStreamModelRegistrationTests {
  private const string REGISTRY = "PerspectiveRunnerRegistry.g.cs";

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ASingleStreamPerspective_RegistersItsStreamModelOverItsRunnerAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } }
public record RowsModel { [StreamId] public Guid ListId { get; init; } public int Count { get; init; } }

public class RowsPerspective : IPerspectiveFor<RowsModel, RowAdded> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData with { Count = currentData.Count + 1 };
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY);
    await Assert.That(registry).Contains(
      "TryAddScoped<global::Whizbang.Core.Perspectives.IStreamModel<global::TestNamespace.RowsModel>>(services, "
      + "sp => new global::Whizbang.Core.Perspectives.StreamModel<global::TestNamespace.RowsModel>("
      + "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RowsPerspectiveRunner>(sp), sp));");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AGlobalPerspective_RegistersNoStreamModelAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } public string Owner { get; init; } = ""; }
public record OwnerModel { [StreamId] public Guid Id { get; init; } public int Count { get; init; } }

public class OwnerPerspective : IGlobalPerspectiveFor<OwnerModel, string, RowAdded> {
  public string GetPartitionKey(RowAdded @event) => @event.Owner;
  public OwnerModel Apply(OwnerModel currentData, RowAdded @event) => currentData with { Count = currentData.Count + 1 };
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY);
    await Assert.That(registry).Contains("services.AddScoped<OwnerPerspectiveRunner>();");
    await Assert.That(registry).DoesNotContain("IStreamModel<");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_APerspectiveThatIsAlsoGlobal_RegistersNoStreamModelAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } }
public record OwnerSet : IEvent { [StreamId] public Guid ListId { get; init; } public string Owner { get; init; } = ""; }
public record RowsModel { [StreamId] public Guid ListId { get; init; } public int Count { get; init; } }

public class MixedPerspective : IPerspectiveFor<RowsModel, RowAdded>, IGlobalPerspectiveFor<RowsModel, string, OwnerSet> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData;
  public string GetPartitionKey(OwnerSet @event) => @event.Owner;
  public RowsModel Apply(RowsModel currentData, OwnerSet @event) => currentData;
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    await Assert.That(GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY)).DoesNotContain("IStreamModel<");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_TwoPerspectivesOfOneModel_RegisterNoStreamModelForItAsync() {
    const string source = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestNamespace;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } }
public record RowsModel { [StreamId] public Guid ListId { get; init; } public int Count { get; init; } }
public record OtherModel { [StreamId] public Guid ListId { get; init; } }

public class FirstPerspective : IPerspectiveFor<RowsModel, RowAdded> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData;
}

public class SecondPerspective : IPerspectiveFor<RowsModel, RowAdded> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData;
}

public class OtherPerspective : IPerspectiveFor<OtherModel, RowAdded> {
  public OtherModel Apply(OtherModel currentData, RowAdded @event) => currentData;
}
""";

    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerRegistryGenerator>(source);

    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY);
    await Assert.That(registry).DoesNotContain("IStreamModel<global::TestNamespace.RowsModel>")
      .Because("two folds of one model would answer differently, and neither is the model's");
    await Assert.That(registry).Contains("IStreamModel<global::TestNamespace.OtherModel>");
  }
}
